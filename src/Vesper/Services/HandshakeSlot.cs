namespace Vesper.Services;

/// <summary>批量连接从读取信任记录到 Shell 就绪共用一个名额。等待指纹决定期间须让其他目标继续。</summary>
internal sealed class HandshakeSlot(SemaphoreSlim? batch, Func<HostKeyPrompt, CancellationToken, Task<HostKeyDecision>> decide) : IDisposable
{
    private bool _held;

    public void Dispose() => Release();

    internal async Task EnterAsync(CancellationToken ct)
    {
        if (batch is not null)
        {
            await batch.WaitAsync(ct);
            _held = true;
        }
    }

    internal void Release()
    {
        if (_held)
        {
            _held = false;
            batch!.Release();
        }
    }

    internal async Task<HostKeyDecision> DecideAsync(HostKeyPrompt prompt, CancellationToken ct)
    {
        Release();
        var answer = await decide(prompt, ct);
        if (answer == HostKeyDecision.Trust)
        {
            // 重新取得名额后才提交并复核修订号，排队期间的撤销不会被旧快照覆盖。
            await EnterAsync(ct);
        }
        return answer;
    }
}
