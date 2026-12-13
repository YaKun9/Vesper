using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class SessionApprovalTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovalCanOnlyResolveOnceOnTheOriginalConnection(bool approved)
    {
        await using var origin = await LoopbackHost.StartAsync();
        await using var other = await LoopbackHost.StartAsync();
        using var manager = new SessionManager { IsBroadcastEnabled = true };
        var agent = new OpsAgentService(manager);
        var first = manager.CreateSession(origin.Profile);
        var firstChat = manager.Conversations.For(first);
        await origin.ConnectAsync(first);
        var second = manager.CreateSession(other.Profile, activate: false);
        await other.ConnectAsync(second);

        var secondChat = manager.Conversations.For(second);
        // 同一回合从发起到审批期间切换活动标签，不应改变工具调用的目标。
        var pendingTurn = RequestApprovalAsync(agent, firstChat, origin.Ai);
        manager.ActivateSession(second);
        var pending = await pendingTurn;
        Assert.Same(firstChat, pending.Conversation);
        Assert.Same(first, pending.Conversation.Terminal);
        Assert.Null(secondChat.PendingApproval);
        Assert.Empty(origin.Commands);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(secondChat));
        Assert.Same(pending, firstChat.PendingApproval);

        await ResolveAsync(firstChat);
        Assert.Null(firstChat.PendingApproval);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(firstChat));
        Assert.Empty(other.Commands);
        Assert.Empty(other.Input);
        Assert.Equal(approved ? "printf vesper-test\n" : string.Empty, origin.Commands);

        Task ResolveAsync(AgentConversation conversation) => agent.ResolveApprovalAsync(conversation, origin.Ai, pending, approved, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken);
    }

    [AvaloniaFact]
    public async Task DisconnectInvalidatesPendingDecisionEvenAfterReconnecting()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        await host.ConnectAsync(session);
        var pending = await RequestApprovalAsync(agent, conversation, host.Ai);
        session.Disconnect();
        Assert.Null(conversation.PendingApproval);
        Assert.Null(conversation.AgentSession);
        await host.ConnectAsync(session);
        Assert.True(session.IsConnected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(conversation, host.Ai, pending, true, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken));
        Assert.Empty(host.Commands);
    }

    [AvaloniaFact]
    public async Task TerminalBroadcastExcludesApprovalInjectionAndBlocksControlCharacters()
    {
        await using var origin = await LoopbackHost.StartAsync();
        await using var other = await LoopbackHost.StartAsync();
        using var manager = new SessionManager { IsBroadcastEnabled = true };
        var agent = new OpsAgentService(manager);
        var viewModel = new MainViewModel(manager, agent);
        var first = manager.CreateSession(origin.Profile);
        var firstChat = manager.Conversations.For(first);
        await origin.ConnectAsync(first);
        var second = manager.CreateSession(other.Profile, activate: false);
        await other.ConnectAsync(second);
        origin.Ai.Model = "multiline";
        var pending = await RequestApprovalAsync(agent, firstChat, origin.Ai);
        Assert.Contains('\n', pending.CommandPreview);
        Assert.False(firstChat.CanInjectPendingApproval);
        viewModel.InjectPendingToTerminalCommand.Execute(null);
        firstChat.ResetChat();
        origin.Ai.Model = "local";
        await RequestApprovalAsync(agent, firstChat, origin.Ai);
        Assert.True(firstChat.CanInjectPendingApproval);
        viewModel.InjectPendingToTerminalCommand.Execute(null);

        // 以同一有序 PTY 上的后续广播作为屏障，避免用固定延时推断另一端没收到回填。
        manager.RouteText(first, "marker");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!origin.Input.EndsWith("marker", StringComparison.Ordinal) || !other.Input.EndsWith("marker", StringComparison.Ordinal))
        {
            await Task.Delay(15, timeout.Token);
        }
        Assert.Equal("printf vesper-testmarker", origin.Input);
        Assert.Equal("marker", other.Input);
        Assert.Empty(origin.Commands);
        Assert.Empty(other.Commands);
    }

    [AvaloniaTheory]
    [InlineData("disconnect")]
    [InlineData("takeover")]
    [InlineData("close")]
    [InlineData("downgrade")]
    public async Task UnselectedHostCannotInterruptAnApproval(string reason)
    {
        await using var origin = await LoopbackHost.StartAsync();
        await using var other = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var first = manager.CreateSession(origin.Profile);
        var second = manager.CreateSession(other.Profile, activate: false);
        await origin.ConnectAsync(first);
        await other.ConnectAsync(second);
        var previous = AppSettings.Current.Ai;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(origin.Ai);
            var chat = manager.Conversations.For(first);
            chat.Targets.Add(second);
            var inactive = chat.Targets.Items[1];
            var grant = Assert.IsType<FullAccessRequest>(manager.Conversations.CaptureFullAccess(inactive));
            Assert.True(manager.TryGrantFullAccess(grant));
            inactive.IsSelected = false;
            var pending = await RequestApprovalAsync(agent, chat, origin.Ai);
            var originalSession = chat.AgentSession;
            var revision = chat.Revision;
            switch (reason)
            {
                case "disconnect":
                    second.Disconnect();
                    break;
                case "takeover":
                    manager.Conversations.SetManual(second, true);
                    break;
                case "close":
                    manager.CloseSession(second);
                    break;
                case "downgrade":
                    Assert.True(chat.TrySetAgentAccess(inactive, AgentAccessMode.ReadOnly));
                    break;
            }

            Assert.True(inactive.Released || !inactive.IsFull);
            Assert.Same(pending, chat.PendingApproval);
            Assert.Same(originalSession, chat.AgentSession);
            Assert.Equal(revision, chat.Revision);
            Assert.False(chat.Plan.Paused);
            var reply = AgentChatMessage.CreateStreamingAssistant();
            await agent.ResolveApprovalAsync(chat, origin.Ai, pending, true, reply, TestContext.Current.CancellationToken);
            reply.Complete();
            Assert.Equal("printf vesper-test\n", origin.Commands);
            Assert.Empty(other.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = previous;
        }
    }

    [AvaloniaFact]
    public async Task RejectAtRequestLimitRecordsTheDecisionAndReleasesTheClient()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var chat = manager.Conversations.For(session);
        var pending = await RequestApprovalAsync(agent, chat, host.Ai);
        var lease = agent.RentClient(host.Ai);
        var client = lease.Client;
        lease.Dispose();
        // 首次提问占一次请求。拒绝仍须记账，续接不能越过第 48 次请求。
        for (var i = 1; i < 48; i++)
        {
            chat.Plan.Request();
        }

        var reply = AgentChatMessage.CreateStreamingAssistant();
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(chat, host.Ai, pending, false, reply, TestContext.Current.CancellationToken));
        reply.Complete();
        Assert.Null(chat.PendingApproval);
        Assert.Empty(host.Commands);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.WorkspaceRejected), Assert.Single(chat.Plan.Evidence).Result);

        // 填满空闲池后，已拒绝的回合不能再占用活动租约。
        for (var i = 0; i < 4; i++)
        {
            using var replacement = agent.RentClient(new AiSettings { Model = $"other-{i}", Endpoint = host.Ai.Endpoint, ApiKey = host.Ai.ApiKey });
        }
        using var next = agent.RentClient(host.Ai);
        Assert.NotSame(client, next.Client);
    }

    private static async Task<PendingApprovalItem> RequestApprovalAsync(OpsAgentService agent, AgentConversation conversation, AiSettings ai)
    {
        var message = AgentChatMessage.CreateStreamingAssistant();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await agent.AskAsync(conversation, ai, "request", message, timeout.Token);
        message.Complete();
        return Assert.IsType<PendingApprovalItem>(conversation.PendingApproval);
    }
}
