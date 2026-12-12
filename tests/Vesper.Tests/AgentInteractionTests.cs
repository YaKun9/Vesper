using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;
using Vesper.Views;

namespace Vesper.Tests;

public sealed class AgentInteractionTests
{
    [AvaloniaFact]
    public async Task HealthRunsOnlyTheFiveChecksOnTheOriginalConnection()
    {
        await using var host = await LoopbackHost.StartAsync();
        host.Ai.Model = "health";
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var other = manager.CreateSession(host.Profile);
        var prompt = AgentSlashCommands.Parse("/health extra")!;
        var message = AgentChatMessage.CreateStreamingAssistant();
        await agent.AskAsync(manager.Conversations.For(session), host.Ai, prompt.CreateModelPrompt(), message, TestContext.Current.CancellationToken);
        message.Complete();

        Assert.Equal(["system_overview", "cpu_and_load", "memory_usage", "disk_usage", "failed_services"], message.ToolCalls.Select(item => item.Detail));
        Assert.Equal(5, host.Commands.Count(c => c == '\n'));
        Assert.Null(manager.Conversations.For(session).PendingApproval);
        Assert.Empty(manager.Conversations.For(other).ChatMessages);
        Assert.Same(other, manager.ActiveSession);
    }

    [AvaloniaFact]
    public async Task NoHealthCheckWithoutActiveConnection()
    {
        await using var host = await LoopbackHost.StartAsync();
        host.Ai.Model = "health";
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        var message = AgentChatMessage.CreateStreamingAssistant();
        await agent.AskAsync(manager.Conversations.For(session), host.Ai, "request", message, TestContext.Current.CancellationToken);
        message.Complete();

        Assert.Empty(message.ToolCalls);
        Assert.Empty(host.Commands);
    }

    [AvaloniaFact]
    public void ChatOnlyCreatesMarkdownForVisibleAnswers()
    {
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var previous = AppSettings.Current.DockLayout;
        AppSettings.Current.DockLayout = null;
        var view = new MainView { DataContext = main };
        var window = new Window { Width = 1150, Height = 750, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var conversation = main.Conversations.Current;
            for (var i = 0; i < 100; i++)
            {
                conversation.ChatMessages.Add(AgentChatMessage.CreateStatic(AgentMessageRole.User, "q"));
                conversation.ChatMessages.Add(AgentChatMessage.CreateNotice("notice"));
                var answer = AgentChatMessage.CreateStreamingAssistant();
                answer.AppendDelta("OK");
                answer.Complete();
                conversation.ChatMessages.Add(answer);
            }

            Dispatcher.UIThread.RunJobs();
            var markdowns = view.GetVisualDescendants().OfType<Markdown>().ToArray();
            Assert.InRange(markdowns.Length, 1, 25);
            Assert.All(markdowns, markdown => Assert.Equal(AgentMessageRole.Assistant, Assert.IsType<AgentChatMessage>(markdown.DataContext).Role));
            conversation.ResetChat();
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(view.GetVisualDescendants().OfType<Markdown>());
        }
        finally
        {
            window.Close();
            AppSettings.Current.DockLayout = previous;
        }
    }

    [AvaloniaFact]
    public async Task DefaultChangesKeepApprovalButServiceChangesInvalidateIt()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var original = AppSettings.Current.Ai;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            AppSettings.Current.Save();
            var main = new MainViewModel(manager, agent);
            manager.ActivateSession(session);
            main.Conversations.Include(main.Conversations.Current);
            var message = AgentChatMessage.CreateStreamingAssistant();
            await agent.AskAsync(manager.Conversations.For(session), host.Ai, "request", message, TestContext.Current.CancellationToken);
            message.Complete();
            var pending = Assert.IsType<PendingApprovalItem>(manager.Conversations.For(session).PendingApproval);
            var editor = main.CreateGlobalSettings();
            editor.OpenServiceCommand.Execute(AppSettings.Current.Ai.Services.Single());
            editor.Catalog.Apply(editor.Catalog.Prepare()!, 0);
            Assert.Same(pending, manager.Conversations.For(session).PendingApproval);
            editor.Catalog.SelectedDefault = editor.Catalog.Defaults.Single(option => option.Reference is null);
            Assert.Same(pending, main.Conversations.Current.PendingApproval);
            editor.OpenServiceCommand.Execute(AppSettings.Current.Ai.Services.Single());
            editor.Ai.ApiKey = "changed";
            var change = editor.Catalog.Prepare()!;
            Assert.Equal(1, main.Conversations.CountAffected(change));
            editor.Catalog.Apply(change, 1);
            Assert.Null(manager.Conversations.For(session).PendingApproval);
            Assert.True(session.IsConnected);
            Assert.Empty(host.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = original;
            AppSettings.Current.Save();
        }
    }

    [AvaloniaFact]
    public async Task ComposerHonorsCompositionAndLocalSlashCommands()
    {
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var view = new MainView { DataContext = main };
        var window = new Window { Width = 1150, Height = 750, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var input = view.FindControl<TextBox>("AgentPromptInput")!;
            var presenter = Assert.Single(input.GetVisualDescendants().OfType<TextPresenter>());
            main.Composer.Prompt = "/ser";
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
            Assert.Equal("/service ", main.Composer.Prompt);
            main.Composer.Prompt = "/clear";
            presenter.PreeditText = "预编辑";
            main.Conversations.Current.ChatMessages.Add(AgentChatMessage.CreateNotice("saved"));
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Single(main.Conversations.Current.ChatMessages);
            presenter.PreeditText = string.Empty;
            main.Composer.Prompt = "/c";
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Equal("/clear", main.Composer.Prompt);
            Assert.Single(main.Conversations.Current.ChatMessages);

            var original = manager.ActiveSession;
            main.Composer.Prompt = "/diagnose";
            input.SelectionStart = 2;
            input.SelectionEnd = 6;
            Assert.True(main.Composer.Menu.IsOpen);
            manager.CreateSession(new HostProfile());
            Assert.Empty(main.Composer.Prompt);
            Assert.False(main.Composer.Menu.IsOpen);
            main.Composer.Prompt = "/clear";
            manager.ActivateSession(original);
            Assert.Equal("/diagnose", main.Composer.Prompt);
            Assert.False(main.Composer.Menu.IsOpen);
            Assert.Equal((2, 6), (input.SelectionStart, input.SelectionEnd));

            foreach (var invalid in new[] { "/?", "/clear extra", "/service", "/service nginx!", "/health", "/ports", "/disk", "/docker", "/service nginx" })
            {
                main.Composer.Prompt = invalid;
                await main.Composer.SendCommand.ExecuteAsync(null);
                Assert.NotEmpty(main.Composer.Error);
                Assert.Equal(invalid, main.Composer.Prompt);
                Assert.Single(main.Conversations.Current.ChatMessages);
            }
            main.Composer.Prompt = "/clear";
            await main.Composer.SendCommand.ExecuteAsync(null);
            Assert.Empty(main.Conversations.Current.ChatMessages);
            Assert.Null(main.Conversations.Current.AgentSession);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CancellationBetweenChecksPreventsAnotherBatch()
    {
        await using var host = await LoopbackHost.StartAsync();
        host.Ai.Model = "health";
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var message = AgentChatMessage.CreateStreamingAssistant();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        message.ToolCalls.CollectionChanged += (_, _) =>
        {
            if (message.ToolCalls.Count == 2)
            {
                stop.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.AskAsync(manager.Conversations.For(session), host.Ai, "request", message, stop.Token));
        message.Complete();
        Assert.Equal(2, message.ToolCalls.Count);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.TurnCanceled), message.ToolCalls[1].Status);
        Assert.DoesNotContain("free -h", host.Commands, StringComparison.Ordinal);
        Assert.DoesNotContain("df -hT", host.Commands, StringComparison.Ordinal);
        Assert.DoesNotContain("systemctl", host.Commands, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task StaleHealthRequestCannotUseReconnectedTerminal()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var previous = session.InputConnectionId;
        session.Disconnect();
        await host.ConnectAsync(session);
        var message = AgentChatMessage.CreateStreamingAssistant();
        await ReadOnlyChecks.HealthAsync(manager, session, message, previous, TestContext.Current.CancellationToken);
        message.Complete();
        Assert.Empty(message.ToolCalls);
        Assert.Empty(host.Commands);
        Assert.True(session.IsConnected);
    }

    [AvaloniaFact]
    public async Task ModelMenuVirtualizesRowsAndKeepsManualInput()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var editor = new MainViewModel(manager, new OpsAgentService(manager)).CreateGlobalSettings();
        editor.SelectedSection = SettingsSection.Ai;
        editor.OpenServiceCommand.Execute(null);
        editor.Ai.Protocol = AiProtocol.ChatCompletions;
        editor.Ai.Endpoint = host.Ai.Endpoint;
        editor.Ai.ApiKey = host.Ai.ApiKey;
        editor.Ai.Model = "manual";
        var window = new GlobalSettingsWindow { DataContext = editor };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var button = window.FindControl<TKCode.Arc.Button>("ModelDirectoryButton")!;
            button.RaiseEvent(new RoutedEventArgs(TKCode.Arc.Button.ClickEvent));
            await editor.Ai.FetchModelsCommand.ExecutionTask!;
            Dispatcher.UIThread.RunJobs();
            var popup = window.FindControl<Popup>("ModelMenu")!;
            var list = window.FindControl<ListBox>("ModelList")!;
            Assert.True(popup.IsOpen);
            Assert.Equal(1000, list.ItemCount);
            Assert.InRange(list.GetRealizedContainers().Count(), 1, 50);
            Assert.Equal("manual", editor.Ai.Model);
            list.SelectedIndex = 999;
            list.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Equal("local-999", editor.Ai.Model);
            Assert.False(popup.IsOpen);
        }
        finally
        {
            window.Close();
        }
    }
}
