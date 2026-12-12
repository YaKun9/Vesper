using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;
using Vesper.Views;

namespace Vesper.Tests;

public sealed class DoubleApprovalTests
{
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyExplicitDecisionsAreSubmittedTogether(bool first, bool second)
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var main = new MainViewModel(manager, agent);
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        await host.ConnectAsync(session);
        var original = AppSettings.Current.Ai;
        try
        {
            host.Ai.Model = "a12-pair";
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            main.Composer.Prompt = "request";
            await main.Composer.SendCommand.ExecuteAsync(null);
            var message = conversation.ChatMessages[^1];
            var initial = Assert.IsType<PendingApprovalItem>(conversation.PendingApproval);
            Assert.Equal("printf vesper-test", initial.CommandPreview);
            Assert.Equal(["printf vesper-test", "printf vesper-second"], message.ToolCalls.Select(t => t.Detail));
            var firstDecision = DecideAsync(first);
            await DecideAsync(!first);
            await firstDecision;
            var next = Assert.IsType<PendingApprovalItem>(conversation.PendingApproval);
            Assert.Equal("printf vesper-second", next.CommandPreview);
            Assert.Equal(3, conversation.ChatMessages.Count);
            Assert.Equal(AgentMessageRole.Notice, conversation.ChatMessages[^1].Role);
            Assert.Equal(AppLangResources.Get(first ? AppLangResourceKind.ApprovalAccepted : AppLangResourceKind.ApprovalDeclined), message.ToolCalls[0].Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(conversation, host.Ai, initial, true, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken));
            Assert.Same(next, conversation.PendingApproval);
            Assert.Empty(host.Commands);
            Assert.Empty(host.LogRequest);

            await DecideAsync(second);
            Assert.Null(conversation.PendingApproval);
            Assert.Equal(AppLangResources.Get(second ? AppLangResourceKind.ApprovalAccepted : AppLangResourceKind.ApprovalDeclined), message.ToolCalls[1].Status);
            var expected = (first ? "printf vesper-test\n" : string.Empty) + (second ? "printf vesper-second\n" : string.Empty);
            Assert.Equal(expected, host.Commands);
            Assert.Equal($"1={first},2={second}", host.LogRequest);
            await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(conversation, host.Ai, next, true, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken));
            Assert.Equal(expected, host.Commands);
            Assert.DoesNotContain(manager.Logs, entry => entry.Message.Contains(initial.CommandPreview, StringComparison.Ordinal) || entry.Message.Contains(next.CommandPreview, StringComparison.Ordinal));

            Task DecideAsync(bool approved) => (approved ? main.ApprovePendingCommand : main.RejectPendingCommand).ExecuteAsync(null);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }

    [AvaloniaTheory]
    [InlineData("cancel")]
    [InlineData("token")]
    [InlineData("clear")]
    [InlineData("service")]
    [InlineData("reconnect")]
    [InlineData("downgrade")]
    public async Task InvalidatingAGroupNeverRunsAnEarlierApproval(string cause)
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var main = new MainViewModel(manager, agent);
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        await host.ConnectAsync(session);
        var original = AppSettings.Current.Ai;
        try
        {
            host.Ai.Model = "a12-pair";
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            main.Composer.Prompt = "request";
            await main.Composer.SendCommand.ExecuteAsync(null);
            var message = conversation.ChatMessages[^1];
            await main.ApprovePendingCommand.ExecuteAsync(null);
            var next = Assert.IsType<PendingApprovalItem>(conversation.PendingApproval);
            switch (cause)
            {
                case "cancel":
                    Assert.True(main.CancelAgentTurnCommand.CanExecute(null));
                    main.CancelAgentTurnCommand.Execute(null);
                    break;
                case "token":
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.ResolveApprovalAsync(conversation, host.Ai, next, true, AgentChatMessage.CreateStreamingAssistant(), new CancellationToken(true)));
                    break;
                case "clear":
                    main.Composer.Prompt = "/clear";
                    await main.Composer.SendCommand.ExecuteAsync(null);
                    Assert.Empty(conversation.ChatMessages);
                    break;
                case "service":
                    var previous = AppSettings.Current.Ai;
                    var service = Assert.Single(previous.Services);
                    AppSettings.Current.Ai = previous with { Services = [service with { Revision = service.Revision + 1 }] };
                    manager.Conversations.ApplyCatalog(previous);
                    break;
                case "downgrade":
                    Assert.Null(manager.CaptureFullAccess());
                    Assert.True(conversation.TrySetAgentAccess(AgentAccessMode.ReadOnly));
                    Assert.True(manager.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess())));
                    Assert.Null(conversation.AgentSession);
                    break;
                case "reconnect":
                    session.Disconnect();
                    await host.ConnectAsync(session);
                    break;
            }
            Dispatcher.UIThread.RunJobs();
            Assert.Null(conversation.PendingApproval);
            Assert.All(message.ToolCalls, item => Assert.Equal(AppLangResources.Get(AppLangResourceKind.TurnCanceled), item.Status));
            await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(conversation, host.Ai, next, true, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken));
            Assert.Empty(host.LogRequest);
            Assert.Empty(host.Commands);
            if (cause == "cancel")
            {
                // 停止时已有一条本地批准。再次提问由 SDK 结束上轮请求，不能把本地决定带入新回合。
                main.Composer.Prompt = "follow-up";
                await main.Composer.SendCommand.ExecuteAsync(null);
                Assert.Equal("1=False,2=False", host.LogRequest);
                Assert.Null(conversation.PendingApproval);
                Assert.Empty(host.Commands);
            }
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }

    [AvaloniaFact]
    public async Task DoubleClickCannotApproveNextCardAndInjectionStaysOnOrigin()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var other = await LoopbackHost.StartAsync();
        using var manager = new SessionManager { IsBroadcastEnabled = true };
        var agent = new OpsAgentService(manager);
        var main = new MainViewModel(manager, agent);
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        await host.ConnectAsync(session);
        var secondSession = manager.CreateSession(other.Profile, activate: false);
        await other.ConnectAsync(secondSession);
        var layout = AppSettings.Current.DockLayout;
        AppSettings.Current.DockLayout = null;
        var view = new MainView { DataContext = main };
        var window = new Window { Width = 1200, Height = 820, Content = view };
        var original = AppSettings.Current.Ai;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            manager.ActivateSession(session);
            host.Ai.Model = "a12-pair";
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            main.Composer.Prompt = "request";
            await main.Composer.SendCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var approve = view.GetVisualDescendants().OfType<TKCode.Arc.Button>().Single(b => ReferenceEquals(b.Command, main.ApprovePendingCommand));
            Assert.True(approve.IsEffectivelyVisible && approve.IsEffectivelyEnabled);
            // 布局完成时命中区域可能仍属于上一帧。等卡片真正可点击后，两次按下使用同一位置。
            using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Point point;
            do
            {
                await Task.Delay(10, ready.Token);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                point = approve.TranslatePoint(new Point(approve.Bounds.Width / 2, approve.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point, RawInputModifiers.None);
            } while (!approve.IsPointerOver);
            var accepted = 0;
            approve.Click += (_, _) => accepted++;
            for (var i = 0; i < 2; i++)
            {
                window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Equal(1, accepted);
            Assert.Equal("printf vesper-second", conversation.PendingApprovalCommand);
            Assert.Empty(host.Commands);
            var pending = conversation.PendingApproval!;
            manager.ActivateSession(secondSession);
            await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(manager.Conversations.For(secondSession), host.Ai, pending, true, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken));
            main.InjectPendingToTerminalCommand.Execute(null);
            manager.ActivateSession(session);
            main.InjectPendingToTerminalCommand.Execute(null);
            manager.RouteText(session, "marker");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!host.Input.EndsWith("marker", StringComparison.Ordinal) || !other.Input.EndsWith("marker", StringComparison.Ordinal))
            {
                await Task.Delay(10, timeout.Token);
            }
            Assert.Equal("printf vesper-secondmarker", host.Input);
            Assert.Equal("marker", other.Input);
            Assert.Empty(host.Commands);
            Assert.Empty(other.Commands);
            Assert.DoesNotContain(manager.Logs, entry => entry.Message.Contains(pending.CommandPreview, StringComparison.Ordinal));
        }
        finally
        {
            AppSettings.Current.Ai = original;
            window.Close();
            AppSettings.Current.DockLayout = layout;
        }
    }
}
