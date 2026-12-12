using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;
using Vesper.Views;

namespace Vesper.Tests;

public sealed class DesktopPersistenceTests
{
    [AvaloniaFact]
    public void ReopeningTallLogsLeavesSpaceForDocumentsAndOtherToolPanes()
    {
        using var sessions = new SessionManager();
        var previous = AppSettings.Current.DockLayout;
        AppSettings.Current.DockLayout = null;
        var view = new MainView { DataContext = new MainViewModel(sessions, new OpsAgentService(sessions)) };
        var window = new Window { Width = 1280, Height = 920, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var dock = Assert.Single(view.GetVisualDescendants().OfType<DockLayout>());
            var declared = dock.SaveLayout();
            var stack = DocumentStack();
            stack.Children[0].Size = 22;
            stack.Children[1].Size = 78;
            window.UpdateLayout();
            view.ToggleLogsPane();
            window.Height = 520;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            view.ToggleLogsPane();
            Assert.True(dock.LoadLayout(dock.SaveLayout()));
            window.UpdateLayout();
            Assert.True(Assert.Single(DocumentStack().Children.OfType<DockDocumentArea>()).Size > 0);

            window.Height = 800;
            Dispatcher.UIThread.RunJobs();
            Assert.True(dock.LoadLayout(declared));
            var agent = dock.Workspace.FindPane("agent")!;
            Assert.True(dock.Move(agent, DockTarget.DocumentArea(DockPosition.Top)));
            stack = DocumentStack();
            stack.Children[0].Size = 25;
            stack.Children[1].Size = 47;
            stack.Children[2].Size = 28;
            window.UpdateLayout();
            var logs = dock.Workspace.FindPane("logs")!;
            var top = agent.Bounds.Height;
            var height = logs.Bounds.Height;
            for (var i = 0; i < 10; i++)
            {
                view.ToggleLogsPane();
                view.ToggleLogsPane();
                Assert.InRange(Math.Abs(agent.Bounds.Height - top), 0, 1);
                Assert.InRange(Math.Abs(logs.Bounds.Height - height), 0, 1);
            }
            Assert.True(dock.LoadLayout(dock.SaveLayout()));
            window.UpdateLayout();
            Assert.InRange(Math.Abs(agent.Bounds.Height - top), 0, 1);
            Assert.InRange(Math.Abs(logs.Bounds.Height - height), 0, 1);

            DockSplit DocumentStack() => Assert.IsType<DockSplit>(dock.Workspace.FindPane("logs")!.Group!.Parent);
        }
        finally
        {
            window.Close();
            AppSettings.Current.DockLayout = previous;
        }
    }

    [AvaloniaFact]
    public void ReopeningDockPanesPreservesSidebarsAndLogHeight()
    {
        using var sessions = new SessionManager();
        var previous = AppSettings.Current.DockLayout;
        AppSettings.Current.DockLayout = null;
        var view = new MainView { DataContext = new MainViewModel(sessions, new OpsAgentService(sessions)) };
        var window = new Window { Width = 1280, Height = 800, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var dock = Assert.Single(view.GetVisualDescendants().OfType<DockLayout>());
            Assert.True(dock.LoadLayout(dock.SaveLayout()));
            window.UpdateLayout();
            var session = sessions.ActiveSession;
            var terminal = Assert.Single(view.GetVisualDescendants().OfType<TKCode.Terminal.Avalonia.TerminalView>());
            Assert.True(terminal.Focus());
            var sizes = Measure();
            for (var i = 0; i < 10; i++)
            {
                ToggleAll();
                ToggleAll();
                Assert.Equal(sizes, Measure());
                Assert.Same(session, sessions.ActiveSession);
                Assert.True(terminal.IsFocused);
            }

            void ToggleAll()
            {
                view.ToggleHostsPane();
                view.ToggleLogsPane();
                view.ToggleAgentPane();
                window.UpdateLayout();
            }

            (double Left, double Right, double Height) Measure()
            {
                var hosts = dock.Workspace.FindPane("hosts")!;
                var agent = dock.Workspace.FindPane("agent")!;
                var logs = dock.Workspace.FindPane("logs")!;
                Assert.Equal(190, hosts.Group!.MinSize);
                Assert.Equal(280, agent.Group!.MinSize);
                Assert.Equal(96, logs.Group!.MinSize);
                var stack = Assert.IsType<DockSplit>(logs.Group.Parent);
                Assert.Contains(stack.Children, child => child is DockDocumentArea);
                return (hosts.Bounds.Width, agent.Bounds.Width, logs.Bounds.Height);
            }
        }
        finally
        {
            window.Close();
            AppSettings.Current.DockLayout = previous;
        }
    }

    [AvaloniaFact]
    public async Task LatestPreferencesSurviveCredentialCommitAndRejectAnOlderRevision()
    {
        var root = Directory.CreateTempSubdirectory("vesper-save-");
        try
        {
            var store = new FileSettingsStore(Path.Join(root.FullName, "settings.json"), Path.Join(root.FullName, "key"));
            var current = AppSettings.Load(store);
            current.Save();
            var stale = AppSettings.Load(store);
            current.DockLayout = "first";
            current.TrySavePreferences();
            var writing = current.FlushPreferencesAsync();
            current.Hosts[0].Password = "changed";
            current.Save();
            current.DockLayout = "second";
            current.TrySavePreferences();
            current.DockLayout = "final";
            current.TrySavePreferences();
            await writing;
            await current.FlushPreferencesAsync();

            stale.DockLayout = "stale";
            stale.TrySavePreferences();
            await stale.FlushPreferencesAsync();
            Assert.Throws<IOException>(stale.Save);
            var restored = AppSettings.Load(store);
            Assert.Equal(current.CredentialRevision, restored.CredentialRevision);
            Assert.Equal("changed", restored.Hosts[0].Password);
            Assert.Equal("final", restored.DockLayout);
            Assert.Single(root.GetFiles("credentials-*.bin"));
            Assert.DoesNotContain("changed", store.Read(), StringComparison.Ordinal);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [AvaloniaFact]
    public void ReopeningSettingsDoesNotEraseTerminalFontChains()
    {
        var settings = AppSettings.Current;
        var previous = settings.TerminalFontFamily;
        var previousUi = settings.UiFontFamily;
        using var sessions = new SessionManager();
        var main = new MainViewModel(sessions, new OpsAgentService(sessions));
        try
        {
            settings.UiFontFamily = "missing-terminal-face";
            settings.TerminalFontFamily = "missing-terminal-face, Menlo";
            _ = settings.ResolveTerminalFontFamily();
            var editor = main.CreateGlobalSettings();
            Assert.Equal(settings.TerminalFontFamily, editor.SelectedTerminalFont?.Family);
            Assert.Equal(settings.UiFontFamily, editor.SelectedInterfaceFont?.Family);
            Assert.False(editor.SelectedInterfaceFont!.IsAvailable);
            Assert.Equal("missing-terminal-face, Menlo", settings.TerminalFontFamily);
            Assert.DoesNotContain(editor.InterfaceFontOptions, o => o.Family == settings.TerminalFontFamily);
        }
        finally
        {
            settings.TerminalFontFamily = previous;
            settings.UiFontFamily = previousUi;
        }
    }

    [AvaloniaFact]
    public async Task ShutdownCancelsOutstandingTrustWithoutPersistingTheKey()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var sessions = new SessionManager();
        var waiting = sessions.CreateSession(host.Profile);
        var before = KnownHostsStore.Current.Lookup(host.Profile.Host, host.Profile.Port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var handshake = waiting.ConnectAsync(timeout.Token);
        while (waiting.HostKeyConfirmation.Request is null)
        {
            await Task.Delay(10, timeout.Token);
        }
        var request = waiting.HostKeyConfirmation.Request;
        var closed = sessions.CloseAsync();
        request.TrustCommand.Execute(null);
        await closed.WaitAsync(timeout.Token);
        await handshake;
        Dispatcher.UIThread.RunJobs();
        Assert.Null(waiting.HostKeyConfirmation.Request);
        Assert.Empty(sessions.Sessions);
        Assert.True(before.SameTrust(KnownHostsStore.Current.Lookup(host.Profile.Host, host.Profile.Port)));
    }

    [Fact]
    public void RollingLogDrainsInOrderAndOnlyPrunesItsOwnFiles()
    {
        var root = Directory.CreateTempSubdirectory("vesper-logs-");
        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var expired = Path.Join(root.FullName, $"vesper-{today.AddDays(-15):yyyy-MM-dd}.1.log");
            var padded = Path.Join(root.FullName, $"vesper-{today.AddDays(-15):yyyy-MM-dd}.001.log");
            var numbered = Path.Join(root.FullName, $"vesper-{today.AddDays(-15):yyyy-MM-dd}.10.log");
            var retained = Path.Join(root.FullName, $"vesper-{today.AddDays(-14):yyyy-MM-dd}.log");
            var foreign = Path.Join(root.FullName, $"vesper-{today.AddDays(-15):yyyy-MM-dd}-manual.log");
            var current = Path.Join(root.FullName, $"vesper-{today:yyyy-MM-dd}.log");
            File.WriteAllText(expired, string.Empty);
            File.WriteAllText(padded, string.Empty);
            File.WriteAllText(numbered, string.Empty);
            File.WriteAllText(retained, string.Empty);
            File.WriteAllText(foreign, string.Empty);
            using (var file = new AppLogFile(root.FullName))
            {
                for (var i = 0; i < 1000; i++)
                {
                    file.Write("test", $"item-{i} token=private");
                }
                file.Write("Fatal", "flush", LogLevel.Error);
                Assert.Contains("[Fatal] flush", File.ReadAllText(current), StringComparison.Ordinal);
                file.Write("test", "end");
            }
            var lines = File.ReadAllLines(current);
            Assert.Equal(1002, lines.Length);
            for (var i = 0; i < 1000; i++)
            {
                Assert.EndsWith($"item-{i} token=[REDACTED_SECRET]", lines[i], StringComparison.Ordinal);
            }
            Assert.EndsWith("[test] end", lines[^1], StringComparison.Ordinal);
            Assert.False(File.Exists(expired));
            Assert.False(File.Exists(numbered));
            Assert.True(File.Exists(padded));
            Assert.True(File.Exists(retained));
            Assert.True(File.Exists(foreign));
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void LogBatchCrossingRollLimitKeepsTheNextRecordInTheNewVolume()
    {
        var root = Directory.CreateTempSubdirectory("vesper-roll-");
        try
        {
            var day = $"vesper-{DateTime.Now:yyyy-MM-dd}";
            var original = Path.Join(root.FullName, day + ".log");
            using (var stream = File.Create(original))
            {
                stream.SetLength(10 * 1024 * 1024 - 1);
            }
            using (var log = new AppLogFile(root.FullName))
            {
                log.Write("test", "多字节");
                log.Write("test", "next");
            }
            Assert.True(new FileInfo(original).Length > 10 * 1024 * 1024);
            var line = Assert.Single(File.ReadAllLines(Path.Join(root.FullName, day + ".1.log")));
            Assert.EndsWith("[test] next", line, StringComparison.Ordinal);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [AvaloniaFact]
    public void FullLogRealizesOnlyVisibleRowsAndKeepsTheLatestEntries()
    {
        using var sessions = new SessionManager();
        var main = new MainViewModel(sessions, new OpsAgentService(sessions));
        var window = new Window { Width = 1280, Height = 800, Content = new MainView { DataContext = main } };
        try
        {
            window.Show();
            for (var i = 0; i < 600; i++)
            {
                sessions.AppendLog("fixture", $"entry-{i}", (LogLevel)(i % 5));
            }
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var log = Assert.Single(window.GetVisualDescendants().OfType<ItemsControl>(), control => ReferenceEquals(control.ItemsSource, sessions.Logs));
            Assert.Equal(500, sessions.Logs.Count);
            Assert.Equal("entry-100", sessions.Logs[0].Message);
            Assert.Equal("entry-599", sessions.Logs[^1].Message);
            Assert.Equal(LogLevel.Agent, sessions.Logs[^1].Level);
            Assert.InRange(log.GetRealizedContainers().Count(), 1, 100);
            sessions.ClearLogs();
            Assert.Empty(sessions.Logs);
        }
        finally
        {
            window.Close();
        }
    }
}
