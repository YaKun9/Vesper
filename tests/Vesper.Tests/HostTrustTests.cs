using System.Text.Json;
using Vesper.Services;

namespace Vesper.Tests;

public sealed class HostTrustTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vesper-trust-");

    private string StorePath => Path.Join(_directory.FullName, "known_hosts.json");

    public void Dispose() => _directory.Delete(true);

    [Fact]
    public async Task FirstTrustRequiresConfirmationThenPinsRawKeyAcrossAlgorithmNames()
    {
        var store = new KnownHostsStore(StorePath);
        var expected = store.Lookup(" Example.ORG ", 22);
        byte[] key = [1, 2, 3];
        var verification = new HostKeyVerification(store, Decide, 37, expected);
        Assert.False(verification.Accept(key, "rsa-sha2-512"));
        Assert.False(File.Exists(StorePath));
        await verification.ConfirmAsync(TestContext.Current.CancellationToken);

        var persisted = Assert.Single(new KnownHostsStore(StorePath).Trusted());
        Assert.Equal("example.org", persisted.Host);
        Assert.Equal(1, persisted.TrustRevision);
        Assert.True(verification.Accept(key, "rsa-sha2-256"));
        Assert.False(verification.Accept([7, 8, 9], "ssh-ed25519"));
        Assert.Null(verification.Prompt);
        Assert.Null(store.Lookup("example.org", 2222).PublicKeyBase64);

        static Task<HostKeyDecision> Decide(HostKeyPrompt prompt, CancellationToken ct)
        {
            Assert.Equal(37, prompt.ConnectionId);
            Assert.Null(prompt.Expected.PublicKeyBase64);
            Assert.Equal("SHA256:A5BYxvLAy0ksUzsKTRTvd8wPeKvMztUofYShogEc+4E", prompt.Fingerprint);
            return Task.FromResult(HostKeyDecision.Trust);
        }
    }

    [Fact]
    public async Task DecliningAChangedKeyPreservesTheExistingTrust()
    {
        var store = new KnownHostsStore(StorePath);
        var prior = store.Approve(FirstPrompt(store), CancellationToken.None);
        var verification = new HostKeyVerification(store, (_, _) => Task.FromResult(HostKeyDecision.Cancel), 2, prior);
        Assert.False(verification.Accept([6], "rsa-sha2-512"));
        Assert.Equal(prior.FingerprintSha256, verification.Prompt?.Expected.FingerprintSha256);
        await Assert.ThrowsAsync<HostKeyDeclinedException>(() => verification.ConfirmAsync(TestContext.Current.CancellationToken));
        Assert.True(Assert.Single(store.Trusted()).SameTrust(prior));
    }

    [Fact]
    public async Task ConcurrentIdenticalApprovalsIncrementRevisionOnlyOnce()
    {
        var first = new KnownHostsStore(StorePath);
        var second = new KnownHostsStore(StorePath);
        var initial = FirstPrompt(first);
        var pending = FirstPrompt(second) with { ConnectionId = 2 };
        var ct = TestContext.Current.CancellationToken;
        await Task.WhenAll(Task.Run(() => first.Approve(initial, ct), ct), Task.Run(() => second.Approve(pending, ct), ct));
        Assert.Equal(1, Assert.Single(first.Trusted()).TrustRevision);
    }

    [Fact]
    public void ConflictingDecisionsAndStaleRevokeCannotOverwriteNewTrust()
    {
        var store = new KnownHostsStore(StorePath);
        var ct = TestContext.Current.CancellationToken;
        var initial = store.Approve(FirstPrompt(store), ct);
        var replacement = new HostKeyPrompt(2, initial, "ssh-ed25519", [99]);
        var final = store.Approve(replacement, ct);
        Assert.Throws<TrustConflictException>(() => store.Approve(replacement with { Key = [33] }, ct));
        store.Revoke(initial);
        Assert.True(Assert.Single(store.Trusted()).SameTrust(final));
    }

    [Fact]
    public void RevokedKeyCannotBeRestoredByAnOlderPromptOrReusedByAPendingHandshake()
    {
        var store = new KnownHostsStore(StorePath);
        var ct = TestContext.Current.CancellationToken;
        var prompt = FirstPrompt(store);
        var confirmed = store.Approve(prompt, ct);
        store.Revoke(confirmed);

        Assert.Throws<TrustConflictException>(() => store.Approve(prompt, ct));
        var revoked = store.Lookup("host", 22);
        Assert.Equal(2, revoked.TrustRevision);
        Assert.Null(revoked.PublicKeyBase64);
        Assert.Empty(store.Trusted());

        // 即使用户重新批准了相同字节，先前握手仍然持有旧修订号。
        store.Approve(prompt with { Expected = revoked }, ct);
        var verification = new HostKeyVerification(store, (_, _) => throw new InvalidOperationException(), 1, prompt.Expected);
        Assert.Throws<TrustConflictException>(() => verification.PrepareRetry(confirmed));
    }

    [Fact]
    public void CorruptTrustIsRejectedAndNeverReplacedByAnEmptyStore()
    {
        var store = new KnownHostsStore(StorePath);
        var prompt = FirstPrompt(store);
        store.Approve(prompt, TestContext.Current.CancellationToken);
        var damaged = File.ReadAllText(StorePath).Replace("SHA256:", "invalid:", StringComparison.Ordinal);
        File.WriteAllText(StorePath, damaged);
        Assert.Throws<JsonException>(() => store.Lookup("host", 22));
        Assert.Throws<JsonException>(() => store.Approve(prompt, TestContext.Current.CancellationToken));
        Assert.Equal(damaged, File.ReadAllText(StorePath));
    }

    private static HostKeyPrompt FirstPrompt(KnownHostsStore store) => new(1, store.Lookup("host", 22), "ssh-ed25519", [1, 2, 3]);
}
