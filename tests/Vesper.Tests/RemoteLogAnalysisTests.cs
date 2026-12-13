using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;
using Vesper.Views;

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
            var recipient = Assert.IsType<LogRecipient>(browser.CaptureRecipient(Assert.Single(browser.AnalysisTargets())));
            Assert.False(await browser.AnalyzeAsync(entry, recipient with { Revision = recipient.Revision + 1 }));
            Assert.True(browser.HasError);
            Assert.Empty(host.LogRequest);
            await Assert.ThrowsAsync<RemoteFileException>(() => main.AnalyzeRemoteLogAsync(other, workspace, "/service.log", recipient, ct));
            Assert.Empty(host.LogRequest);

            manager.Conversations.For(session).IsAgentBusy = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.AnalyzeRemoteLogAsync(session, workspace, "/service.log", recipient, ct));
            manager.Conversations.For(session).IsAgentBusy = false;
            Assert.Empty(host.LogRequest);

            await main.AnalyzeRemoteLogAsync(session, workspace, "/service.log", recipient, ct);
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
    public async Task FileAnalysisRoutesToTheSelectedMultiHostConversation()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var workspace = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var browser = new RemoteFilesViewModel(session, workspace, main);
        var original = AppSettings.Current.Ai;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai) with { DefaultModel = null };
            var chat = manager.Conversations.New(session);
            Assert.True(manager.Conversations.SelectModel(chat, host.Ai.Reference));
            var other = manager.CreateSession(host.Profile, activate: false);
            chat.Targets.Add(other);
            await File.WriteAllTextAsync(Path.Join(host.Root.FullName, "service.log"), "selected service", ct);
            var entry = Assert.Single(await workspace.ListAsync("/", ct));
            var recipient = Assert.IsType<LogRecipient>(browser.CaptureRecipient(Assert.Single(browser.AnalysisTargets())));
            Assert.Same(chat, recipient.Conversation);
            Assert.True(await browser.AnalyzeAsync(entry, recipient));
            while (chat.IsAgentBusy)
            {
                await Task.Delay(20, ct);
            }
            Assert.Equal(2, chat.ChatMessages.Count);
            Assert.Contains("selected service", host.LogRequest, StringComparison.Ordinal);
            Assert.Empty(host.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }

    [AvaloniaFact]
    public async Task SwitchingConversationsDuringReadCancelsTheConfirmedRecipient()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var workspace = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var browser = new RemoteFilesViewModel(session, workspace, main);
        var original = AppSettings.Current.Ai;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var folder = host.Root.Parent!.FullName;
        var gate = Path.Join(folder, "hold-read");
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            var first = manager.Conversations.New(session);
            var second = manager.Conversations.New(session);
            second.Targets.Add(manager.CreateSession(host.Profile, activate: false));
            var targets = browser.AnalysisTargets();
            Assert.Equal(2, targets.Length);
            var recipient = Assert.IsType<LogRecipient>(browser.CaptureRecipient(targets.Single(target => target.Owner == second)));
            await File.WriteAllTextAsync(Path.Join(host.Root.FullName, "service.log"), "sample", ct);
            var entry = Assert.Single(await workspace.ListAsync("/", ct));
            await File.WriteAllTextAsync(gate, string.Empty, ct);
            var sending = browser.AnalyzeAsync(entry, recipient);
            while (!File.Exists(Path.Join(folder, "reading")))
            {
                await Task.Delay(5, ct);
            }
            manager.Conversations.Select(first);
            File.Delete(gate);
            Assert.False(await sending.WaitAsync(ct));
            Assert.True(browser.HasError);
            Assert.Empty(host.LogRequest);
            Assert.Empty(first.ChatMessages);
            Assert.Empty(second.ChatMessages);
        }
        finally
        {
            File.Delete(gate);
            AppSettings.Current.Ai = original;
        }
    }

    [AvaloniaFact]
    public async Task AnalysisRequiresChoosingBetweenConversationsBeforeConfirmation()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var workspace = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var browser = new RemoteFilesViewModel(session, workspace, main);
        var window = new RemoteFilesWindow { DataContext = browser };
        var original = AppSettings.Current.Ai;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            var first = manager.Conversations.New(session);
            first.Title = "Receive here";
            var second = manager.Conversations.New(session);
            second.Title = "Do not send";
            second.Targets.Add(manager.CreateSession(host.Profile, activate: false));
            await File.WriteAllTextAsync(Path.Join(host.Root.FullName, "service.log"), "chosen file", ct);
            window.Show();
            while (browser.IsBusy)
            {
                await Task.Delay(5, ct);
            }
            browser.Selected = Assert.Single(browser.Entries);
            window.UpdateLayout();
            var analyze = AppLangResources.Get(AppLangResourceKind.FilesAnalyze);
            var button = window.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == analyze).FindAncestorOfType<TKCode.Arc.Button>()!;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var picker = window.FindControl<TKCode.Arc.Dialog>("RecipientDialog")!;
            while (!picker.IsOpen || !Buttons().Any(item => item.DataContext is ConversationTarget))
            {
                await Task.Delay(10, ct);
            }
            var choices = Buttons().Where(item => item.DataContext is ConversationTarget).ToArray();
            Assert.Equal(2, choices.Length);
            Assert.Empty(host.LogRequest);
            choices.Single(item => ((ConversationTarget)item.DataContext!).Owner == first).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (picker.IsOpen || !Buttons().Any(item => Equals(item.Content, analyze)))
            {
                await Task.Delay(10, ct);
            }
            Assert.Empty(host.LogRequest);
            var confirm = Buttons().Single(item => Equals(item.Content, analyze));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (first.ChatMessages.Count == 0 || first.IsAgentBusy)
            {
                await Task.Delay(10, ct);
            }
            Assert.Contains("chosen file", host.LogRequest, StringComparison.Ordinal);
            Assert.Empty(second.ChatMessages);
            Assert.Same(first, manager.Conversations.Current);

            IEnumerable<TKCode.Arc.Button> Buttons() => window.GetVisualDescendants().OfType<TKCode.Arc.Button>();
        }
        finally
        {
            window.Close();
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
