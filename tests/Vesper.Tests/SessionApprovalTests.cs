using Vesper.Models;
using Vesper.Services;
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
        await origin.ConnectAsync(first);
        var second = manager.CreateSession(other.Profile, activate: false);
        await other.ConnectAsync(second);

        // 同一回合从发起到审批期间切换活动标签，不应改变工具调用的目标。
        var pendingTurn = RequestApprovalAsync(agent, first, origin.Ai);
        manager.ActivateSession(second);
        var pending = await pendingTurn;
        Assert.Same(first, pending.TargetSession);
        Assert.Null(second.PendingApproval);
        Assert.Empty(origin.Commands);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(second));
        Assert.Same(pending, first.PendingApproval);

        await ResolveAsync(first);
        Assert.Null(first.PendingApproval);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(first));
        Assert.Empty(other.Commands);
        Assert.Empty(other.Input);
        Assert.Equal(approved ? "printf vesper-test\n" : string.Empty, origin.Commands);

        Task ResolveAsync(SshSessionService session) => agent.ResolveApprovalAsync(session, origin.Ai, pending, approved, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken);
    }

    [AvaloniaFact]
    public async Task DisconnectInvalidatesPendingDecisionEvenAfterReconnecting()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var pending = await RequestApprovalAsync(agent, session, host.Ai);
        session.Disconnect();
        Assert.Null(session.PendingApproval);
        Assert.Null(session.AgentSession);
        await host.ConnectAsync(session);
        Assert.True(session.IsConnected);
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(session, host.Ai, pending, true, AgentChatMessage.CreateStreamingAssistant(), TestContext.Current.CancellationToken));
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
        await origin.ConnectAsync(first);
        var second = manager.CreateSession(other.Profile, activate: false);
        await other.ConnectAsync(second);
        var pending = await RequestApprovalAsync(agent, first, origin.Ai);

        first.PendingApproval = pending with { CommandPreview = "forbidden\n" };
        Assert.False(first.CanInjectPendingApproval);
        viewModel.InjectPendingToTerminalCommand.Execute(null);
        first.PendingApproval = pending;
        Assert.True(first.CanInjectPendingApproval);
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

    private static async Task<PendingApprovalItem> RequestApprovalAsync(OpsAgentService agent, SshSessionService session, AiSettings ai)
    {
        var message = AgentChatMessage.CreateStreamingAssistant();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await agent.AskAsync(session, ai, "request", message, timeout.Token);
        message.Complete();
        return Assert.IsType<PendingApprovalItem>(session.PendingApproval);
    }
}
