using Vesper.Models;

namespace Vesper.Services;

/// <summary>同一 SSH 端点和账户只允许一条自定义命令处于交付中。队列不持有传输锁。</summary>
internal sealed class AgentCommandQueue : IDisposable
{
    private static readonly Lock _gate = new();
    private static readonly Dictionary<HostTarget, AgentCommandQueue> _active = [];
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly HostTarget _endpoint;
    private int _users;

    private AgentCommandQueue(HostTarget endpoint)
    {
        _endpoint = endpoint;
    }

    public void Dispose()
    {
        _slot.Release();
        Leave();
    }

    internal static async Task<AgentCommandQueue> AcquireAsync(HostTarget endpoint, CancellationToken ct)
    {
        // 多份主机配置可能指向同一账户。排队者也占用引用，最后一个使用者离开后才能释放信号量。
        endpoint = endpoint with { Id = string.Empty };
        AgentCommandQueue entry;
        lock (_gate)
        {
            if (!_active.TryGetValue(endpoint, out entry!))
            {
                entry = new AgentCommandQueue(endpoint);
                _active.Add(endpoint, entry);
            }
            entry._users++;
        }
        try
        {
            await entry._slot.WaitAsync(ct);
            return entry;
        }
        catch
        {
            entry.Leave();
            throw;
        }
    }

    private void Leave()
    {
        lock (_gate)
        {
            if (--_users == 0)
            {
                _active.Remove(_endpoint);
                _slot.Dispose();
            }
        }
    }
}
