namespace Vesper.Services;

internal enum HostKeyDecision
{
    Cancel,
    Trust,
}

internal sealed class HostKeyChangedException : IOException;
internal sealed class HostKeyDeclinedException : OperationCanceledException;

/// <summary>一次连接尝试的验证状态。SSH.NET 的同步回调只读快照并比对字节，所有磁盘与人工确认都在回调之外。</summary>
internal sealed class HostKeyVerification(KnownHostsStore store, Func<HostKeyPrompt, CancellationToken, Task<HostKeyDecision>> decide, long id, KnownHostEntry expected)
{
    private bool _pinned;

    internal KnownHostEntry Trust { get; private set; } = expected;
    internal HostKeyPrompt? Prompt { get; private set; }

    internal bool Accept(byte[] key, string algorithm)
    {
        if (Trust.Matches(key))
        {
            _pinned = true;
            return true;
        }
        if (!_pinned)
        {
            Prompt = new HostKeyPrompt(id, Trust, algorithm, key);
        }
        return false;
    }

    internal bool Matches(byte[] key) => Trust.Matches(key);

    internal bool Used(KnownHostEntry previous) => Trust.Host == previous.Host && Trust.Port == previous.Port && Trust.SameTrust(previous);

    internal void VerifyCurrent()
    {
        if (!Trust.SameTrust(store.Lookup(Trust.Host, Trust.Port)))
        {
            throw new TrustConflictException();
        }
    }

    internal async Task ConfirmAsync(CancellationToken ct)
    {
        var prompt = Prompt!;
        Prompt = null;
        ct.ThrowIfCancellationRequested();
        if (await decide(prompt, ct) == HostKeyDecision.Cancel)
        {
            throw new HostKeyDeclinedException();
        }
        ct.ThrowIfCancellationRequested();
        var approved = store.Approve(prompt, ct);
        PrepareRetry(approved);
    }

    internal void PrepareRetry(KnownHostEntry approved)
    {
        Trust = store.Lookup(approved.Host, approved.Port);
        if (!Trust.SameTrust(approved))
        {
            throw new TrustConflictException();
        }
        _pinned = true;
    }

    internal void Connected(CancellationToken ct) => store.Seen(Trust, ct);
}

