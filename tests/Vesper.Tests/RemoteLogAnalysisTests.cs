using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class RemoteLogAnalysisTests
{
    [AvaloniaFact]
    public async Task FileAnalysisUsesOnlyRedactedTextAndNoToolsOnTheOriginalSession()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager { IsBroadcastEnabled = true };
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var workspace = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var other = manager.CreateSession(host.Profile);
        var original = AppSettings.Current.Ai;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            var sample = "service-failed\nTOKEN=example-hidden-value\n-----BEGIN PRIVATE KEY-----\nsecret-must-not-leak\n" + new string('a', 128 * 1024) + "truncated-tail\n-----END PRIVATE KEY-----";
            await File.WriteAllTextAsync(Path.Join(host.Root.FullName, "service.log"), sample, ct);
            var browser = new RemoteFilesViewModel(session, workspace, main);
            var entry = Assert.Single(await workspace.ListAsync("/", ct));
            var recipient = Assert.IsType<LogRecipient>(browser.CaptureRecipient());
            Assert.False(await browser.AnalyzeAsync(entry, recipient with { Revision = recipient.Revision + 1 }));
            Assert.True(browser.HasError);
            Assert.Empty(host.LogRequest);
            await Assert.ThrowsAsync<RemoteFileException>(() => main.AnalyzeRemoteLogAsync(other, workspace, "/service.log", ct));
            Assert.Empty(host.LogRequest);

            manager.Conversations.For(session).IsAgentBusy = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.AnalyzeRemoteLogAsync(session, workspace, "/service.log", ct));
            manager.Conversations.For(session).IsAgentBusy = false;
            Assert.Empty(host.LogRequest);

            await main.AnalyzeRemoteLogAsync(session, workspace, "/service.log", ct);
            while (manager.Conversations.For(session).IsAgentBusy)
            {
                await Task.Delay(20, ct);
            }
            Assert.Same(other, manager.ActiveSession);
            Assert.Empty(manager.Conversations.For(other).ChatMessages);
            Assert.Equal(2, manager.Conversations.For(session).ChatMessages.Count);
            Assert.Contains("service-failed", host.LogRequest, StringComparison.Ordinal);
            Assert.Contains("[REDACTED_SECRET]", host.LogRequest, StringComparison.Ordinal);
            Assert.Contains("[REDACTED_PRIVATE_KEY]", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("example-hidden-value", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-must-not-leak", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("truncated-tail", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("service-failed", manager.Conversations.For(session).ChatMessages[0].Text, StringComparison.Ordinal);
            Assert.Null(manager.Conversations.For(session).PendingApproval);
            Assert.Empty(host.Input);
            Assert.Empty(host.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }

    [AvaloniaFact]
    public async Task TerminalTailDoesNotExposeMultilineSecretAfterDroppingTheFieldName()
    {
        var suffix = string.Concat(Enumerable.Repeat("\r\nvisible", 8));
        foreach (var (value, closed) in new[]
        {
            ("\"first\\\" more\r\nsynthetic\r\nlast\"", true),
            ("'first\r\nsynthetic\r\nlast'", true),
            ("\"first\r\nsynthetic\r\nlast", false),
        })
        {
            await using var session = new SshSessionService(new HostProfile());
            session.WriteLocalAnsi($"TOKEN={value}{suffix}\r\n");
            var expected = closed ? suffix.Replace("\r\n", "\n", StringComparison.Ordinal) : string.Empty;
            Assert.Equal("[REDACTED_SECRET]" + expected, session.ReadTerminalTail(10));
        }
    }

    [AvaloniaFact]
    public async Task FileToolRedactsJwtAtEachPrefixBoundaryAndPreservesEmptyFiles()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var path = Path.Join(host.Root.FullName, "sample");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, string.Empty, ct);
        Assert.Empty(await session.ReadRemoteFileAsync("/sample", ct));
        const string Token = "eyJaaaaaaaaaaaa.dummy_leak_marker.testing_signature";
        foreach (var length in new[] { 13, 28, 36, Token.Length })
        {
            var prefix = new string('x', 128 * 1024 - length - 1) + " ";
            await File.WriteAllTextAsync(path, prefix + Token, ct);
            Assert.Equal(prefix + "[REDACTED_JWT]", await session.ReadRemoteFileAsync("/sample", ct));
        }
    }

    [Theory]
    [InlineData("password='quoted value")]
    [InlineData("secret=\"quoted value")]
    [InlineData("token=quoted")]
    [InlineData("DB_PASSWORD_SUFFIX=quoted")]
    [InlineData("TOKEN_TOKEN_TOKEN=quoted")]
    [InlineData("secret_access_key: quoted")]
    [InlineData("""{"password": "user \"quoted\" value"}""")]
    [InlineData("""{"API_KEY":"quoted value""")]
    [InlineData("""{'ACCESS_TOKEN':'quoted value'}""")]
    public void TruncatedSecretIsNotExposed(string input) => Assert.DoesNotContain("quoted", SensitiveDataRedactor.Redact(input), StringComparison.Ordinal);
}
