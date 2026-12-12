using Vesper.Models;

namespace Vesper.Services;

/// <summary>
/// 同一标签页的一次手动连接拥有一份计划。所有状态仅由传输层在生命周期锁内读写。
/// 短时间内反复上线又掉线也消耗同一预算，避免错误配置导致永久重连。
/// </summary>
internal sealed class SshReconnectPlan(HostProfile profile, int keepAliveSeconds, TimeProvider clock)
{
    internal const int Limit = 3;
    private long? _connectedAt;

    internal HostProfile Profile { get; private set; } = profile;
    internal int KeepAliveSeconds { get; private set; } = keepAliveSeconds;
    internal int Attempt { get; private set; }

    internal static int DelaySeconds(int attempt) => 1 << attempt;

    internal void Update(HostProfile updated, int interval)
    {
        Profile = updated;
        KeepAliveSeconds = interval;
    }

    internal void Connected() => _connectedAt = clock.GetTimestamp();

    internal bool TryAdvance()
    {
        if (_connectedAt is { } start && clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(30))
        {
            Attempt = 0;
        }
        _connectedAt = null;
        if (Attempt == Limit)
        {
            return false;
        }
        Attempt++;
        return true;
    }
}
