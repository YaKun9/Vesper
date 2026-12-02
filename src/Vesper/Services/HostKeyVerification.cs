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
    private KnownHostEntry _expected = expected;
    private bool _pinned;

    internal HostKeyPrompt? Prompt { get; private set; }

    internal bool Accept(byte[] key, string algorithm)
    {
        if (_expected.Matches(key))
        {
            _pinned = true;
            return true;
        }
        if (!_pinned)
        {
            Prompt = new HostKeyPrompt(id, _expected, algorithm, key);
        }
        return false;
    }

    internal bool Matches(byte[] key) => _expected.Matches(key);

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
        _expected = store.Lookup(approved.Host, approved.Port);
        if (!_expected.SameTrust(approved))
        {
            throw new TrustConflictException();
        }
        _pinned = true;
    }

    internal void Connected(CancellationToken ct) => store.Seen(_expected, ct);
}

