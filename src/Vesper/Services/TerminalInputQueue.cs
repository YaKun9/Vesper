using System.Threading.Channels;

namespace Vesper.Services;

internal sealed record TerminalWindow(uint Columns, uint Rows, uint Width, uint Height);

/// <summary>单代终端只有一个写者。积压包括正在发送的输入，超过上限时整次拒绝，不能截断粘贴。</summary>
internal sealed class TerminalInputQueue
{
    private const int MaximumBytes = 8 * 1024 * 1024;
    private const int WriteBlockBytes = 64 * 1024;
    private readonly Channel<ReadOnlyMemory<byte>> _input = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(4096) { SingleReader = true });
    private int _bytes;
    private TerminalWindow? _size;

    internal bool TryWrite(ReadOnlyMemory<byte> data)
    {
        if (Interlocked.Add(ref _bytes, data.Length) <= MaximumBytes && _input.Writer.TryWrite(data))
        {
            return true;
        }
        Interlocked.Add(ref _bytes, -data.Length);
        return false;
    }

    // 空消息仅唤醒空闲写者。队列满时已有消费者会检查最新尺寸。
    internal void Resize(TerminalWindow size)
    {
        if (Interlocked.Exchange(ref _size, size) is null)
        {
            _input.Writer.TryWrite(default);
        }
    }

    internal async Task RunAsync(Action<ReadOnlyMemory<byte>> write, Action<TerminalWindow> resize, CancellationToken ct)
    {
        await foreach (var data in _input.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!data.IsEmpty)
            {
                // 32 个标签同时写大段粘贴时，单次同步写满 1 MiB 会让其他连接的工作排队数百毫秒。
                // 分段让出工作线程，仍由同一写者消费整条，下一条输入不能插队。
                var remaining = data;
                while (remaining.Length > WriteBlockBytes)
                {
                    write(remaining[..WriteBlockBytes]);
                    remaining = remaining[WriteBlockBytes..];
                    await Task.Yield();
                    ct.ThrowIfCancellationRequested();
                }
                write(remaining);
                Interlocked.Add(ref _bytes, -data.Length);
            }
            if (Interlocked.Exchange(ref _size, null) is { } size)
            {
                resize(size);
            }
        }
    }
}
