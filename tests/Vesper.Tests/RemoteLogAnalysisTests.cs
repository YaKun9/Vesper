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
            AppSettings.Current.Ai = host.Ai;
            var sample = "service-failed\nTOKEN=example-hidden-value\n-----BEGIN PRIVATE KEY-----\nsecret-must-not-leak\n" +
                new string('a', 128 * 1024) + "truncated-tail\n-----END PRIVATE KEY-----";
            await File.WriteAllTextAsync(Path.Join(host.Root.FullName, "service.log"), sample, ct);
            var browser = new RemoteFilesViewModel(session, workspace, main);
            var entry = Assert.Single(await workspace.ListAsync("/", ct));
            Assert.False(await browser.AnalyzeAsync(entry, original));
            Assert.True(browser.HasError);
            Assert.Empty(host.LogRequest);
            await Assert.ThrowsAsync<RemoteFileException>(() => main.AnalyzeRemoteLogAsync(other, workspace, "/service.log", ct));
            Assert.Empty(host.LogRequest);

            session.IsAgentBusy = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.AnalyzeRemoteLogAsync(session, workspace, "/service.log", ct));
            session.IsAgentBusy = false;
            Assert.Empty(host.LogRequest);

            await main.AnalyzeRemoteLogAsync(session, workspace, "/service.log", ct);
            while (session.IsAgentBusy)
            {
                await Task.Delay(20, ct);
            }
            Assert.Same(session, manager.ActiveSession);
            Assert.Empty(other.ChatMessages);
            Assert.Equal(2, session.ChatMessages.Count);
            Assert.Contains("service-failed", host.LogRequest, StringComparison.Ordinal);
            Assert.Contains("[REDACTED_SECRET]", host.LogRequest, StringComparison.Ordinal);
            Assert.Contains("[REDACTED_PRIVATE_KEY]", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("example-hidden-value", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-must-not-leak", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("truncated-tail", host.LogRequest, StringComparison.Ordinal);
            Assert.DoesNotContain("service-failed", session.ChatMessages[0].Text, StringComparison.Ordinal);
            Assert.Null(session.PendingApproval);
            Assert.Empty(host.Input);
            Assert.Empty(host.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }

    [Theory]
    [InlineData("password='quoted value")]
    [InlineData("secret=\"quoted value")]
    [InlineData("token=quoted")]
    [InlineData("""{"password": "user \"quoted\" value"}""")]
    [InlineData("""{"API_KEY":"quoted value""")]
    [InlineData("""{'ACCESS_TOKEN':'quoted value'}""")]
    public void TruncatedSecretIsNotExposed(string input) => Assert.DoesNotContain("quoted", SensitiveDataRedactor.Redact(input), StringComparison.Ordinal);
}
