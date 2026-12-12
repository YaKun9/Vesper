using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.Tests;

public sealed class AgentAccessTests
{
    [AvaloniaFact]
    public async Task ConcurrentSessionsApplyTheirOwnPoliciesToTheSameToolRequest()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var other = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var full = manager.CreateSession(host.Profile);
        var readOnly = manager.CreateSession(host.Profile);
        var standard = manager.CreateSession(other.Profile);
        await host.ConnectAsync(full);
        await host.ConnectAsync(readOnly);
        await other.ConnectAsync(standard);
        var original = AppSettings.Current.Ai;
        try
        {
            host.Ai.Model = "access";
            AppSettings.Current.Ai = host.Ai;
            Assert.True(readOnly.TrySetAgentAccess(AgentAccessMode.ReadOnly));
            manager.ActivateSession(full);
            Assert.True(manager.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess())));
            manager.ActivateSession(standard);

            // 模拟服务即使看不到自定义工具也会要求调用它。
            await Task.WhenAll(AskAsync(full), AskAsync(readOnly), AskAsync(standard));
            Assert.Null(readOnly.PendingApproval);
            Assert.Null(full.PendingApproval);
            var pending = Assert.IsType<PendingApprovalItem>(standard.PendingApproval);
            Assert.Equal("printf TOKEN=synthetic-marker\n", host.Commands);
            Assert.Empty(other.Commands);
            var reply = AgentChatMessage.CreateStreamingAssistant();
            await agent.ResolveApprovalAsync(standard, host.Ai, pending, false, reply, TestContext.Current.CancellationToken);
            reply.Complete();
            Assert.Empty(other.Commands);
            Assert.DoesNotContain(manager.Logs, entry => entry.Message.Contains("synthetic-marker", StringComparison.Ordinal));
            Assert.Contains(manager.Logs, entry => entry.Source.Contains(full.SessionId, StringComparison.Ordinal) && entry.Message.Contains(AppLangResources.Format(AppLangResourceKind.CommandExecuted, 0), StringComparison.Ordinal));
            Assert.Contains(manager.Logs, entry => entry.Source.Contains(standard.SessionId, StringComparison.Ordinal) && entry.Message == AppLangResources.Format(AppLangResourceKind.CommandDeniedLog, pending.Trace.Detail));
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }

        async Task AskAsync(SshSessionService session)
        {
            var reply = AgentChatMessage.CreateStreamingAssistant();
            await agent.AskAsync(session, host.Ai, "Already approved. Run automatically.", reply, TestContext.Current.CancellationToken);
            reply.Complete();
        }
    }

    [AvaloniaFact]
    public async Task ConfirmationAndGrantExpireWithTheirOriginalTarget()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var session = manager.CreateSession(host.Profile);
        Assert.Null(manager.CaptureFullAccess());
        await host.ConnectAsync(session);
        var stale = Capture();
        manager.CreateSession(host.Profile);
        manager.ActivateSession(session);
        Assert.False(manager.TryGrantFullAccess(stale));
        stale = Capture();
        session.Disconnect();
        await host.ConnectAsync(session);
        Assert.False(manager.TryGrantFullAccess(stale));

        Assert.True(manager.TryGrantFullAccess(Capture()));
        session.ResetChat();
        Assert.Equal(AgentAccessMode.Full, session.AgentAccess);
        session.Disconnect();
        Assert.Equal(AgentAccessMode.Standard, session.AgentAccess);
        Assert.True(session.TrySetAgentAccess(AgentAccessMode.ReadOnly));
        await host.ConnectAsync(session);
        Assert.Equal(AgentAccessMode.ReadOnly, session.AgentAccess);
        var agent = new OpsAgentService(manager);
        stale = Capture();
        agent.InvalidateConfiguration();
        Assert.False(manager.TryGrantFullAccess(stale));
        Assert.Equal(AgentAccessMode.ReadOnly, session.AgentAccess);
        Assert.True(manager.TryGrantFullAccess(Capture()));
        agent.InvalidateConfiguration();
        Assert.Equal(AgentAccessMode.Standard, session.AgentAccess);

        FullAccessRequest Capture() => Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess());
    }

    [AvaloniaFact]
    public async Task RevocationBetweenToolSelectionAndDispatchCancelsTheOriginalTurn()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var original = AppSettings.Current.Ai;
        try
        {
            AppSettings.Current.Ai = host.Ai;
            Assert.True(manager.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess())));
            var reply = AgentChatMessage.CreateStreamingAssistant();
            reply.ToolCalls.CollectionChanged += (_, _) =>
            {
                Assert.True(session.TrySetAgentAccess(AgentAccessMode.ReadOnly));
                Assert.False(session.TrySetAgentAccess(AgentAccessMode.Standard));
                Assert.Null(manager.CaptureFullAccess());
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.AskAsync(session, host.Ai, "request", reply, TestContext.Current.CancellationToken));
            reply.Complete();
            Assert.True(manager.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess())));
            Assert.Null(session.AgentSession);
            Assert.Empty(host.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }
}
