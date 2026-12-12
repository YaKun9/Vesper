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
        var fullChat = manager.Conversations.For(full);
        var readOnlyChat = manager.Conversations.For(readOnly);
        var standardChat = manager.Conversations.For(standard);
        await host.ConnectAsync(full);
        await host.ConnectAsync(readOnly);
        await other.ConnectAsync(standard);
        var original = AppSettings.Current.Ai;
        try
        {
            host.Ai.Model = "access";
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            Assert.True(readOnlyChat.TrySetAgentAccess(AgentAccessMode.ReadOnly));
            manager.ActivateSession(full);
            Assert.True(manager.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess())));
            manager.ActivateSession(standard);

            // 模拟服务即使看不到自定义工具也会要求调用它。
            await Task.WhenAll(AskAsync(fullChat), AskAsync(readOnlyChat), AskAsync(standardChat));
            Assert.Null(readOnlyChat.PendingApproval);
            Assert.Null(fullChat.PendingApproval);
            var pending = Assert.IsType<PendingApprovalItem>(standardChat.PendingApproval);
            Assert.Equal("printf TOKEN=synthetic-marker\n", host.Commands);
            Assert.Empty(other.Commands);
            var reply = AgentChatMessage.CreateStreamingAssistant();
            await agent.ResolveApprovalAsync(standardChat, host.Ai, pending, false, reply, TestContext.Current.CancellationToken);
            reply.Complete();
            Assert.Empty(other.Commands);
            Assert.DoesNotContain(manager.Logs, entry => entry.Message.Contains("synthetic-marker", StringComparison.Ordinal));
            Assert.Contains(manager.Logs, entry => entry.Source.Contains(full.SessionId, StringComparison.Ordinal) && entry.Message.Contains(AppLangResources.Format(AppLangResourceKind.CommandExecuted, 0), StringComparison.Ordinal));
            Assert.Contains(manager.Logs, entry => entry.Source.Contains(standard.SessionId, StringComparison.Ordinal) && entry.Message == AppLangResources.Format(AppLangResourceKind.CommandDeniedLog, pending.ToolName));
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }

        async Task AskAsync(AgentConversation conversation)
        {
            var reply = AgentChatMessage.CreateStreamingAssistant();
            await agent.AskAsync(conversation, host.Ai, "Already approved. Run automatically.", reply, TestContext.Current.CancellationToken);
            reply.Complete();
        }
    }

    [AvaloniaFact]
    public async Task ConfirmationAndGrantExpireWithTheirOriginalTarget()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        var original = AppSettings.Current.Ai;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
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
            conversation.ResetChat();
            Assert.Equal(AgentAccessMode.Full, conversation.AgentAccess);
            session.Disconnect();
            Assert.Equal(AgentAccessMode.Standard, conversation.AgentAccess);
            Assert.True(conversation.TrySetAgentAccess(AgentAccessMode.ReadOnly));
            await host.ConnectAsync(session);
            Assert.Equal(AgentAccessMode.ReadOnly, conversation.AgentAccess);
            stale = Capture();
            ChangeService();
            Assert.False(manager.TryGrantFullAccess(stale));
            Assert.Equal(AgentAccessMode.ReadOnly, conversation.AgentAccess);
            Assert.True(manager.TryGrantFullAccess(Capture()));
            ChangeService();
            Assert.Equal(AgentAccessMode.Standard, conversation.AgentAccess);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }

        void ChangeService()
        {
            var previous = AppSettings.Current.Ai;
            var service = Assert.Single(previous.Services);
            AppSettings.Current.Ai = previous with { Services = [service with { Revision = service.Revision + 1 }] };
            manager.Conversations.ApplyCatalog(previous);
        }

        FullAccessRequest Capture() => Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess());
    }

    [AvaloniaFact]
    public async Task RevocationBetweenToolSelectionAndDispatchCancelsTheOriginalTurn()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        await host.ConnectAsync(session);
        var original = AppSettings.Current.Ai;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            Assert.True(manager.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess())));
            var reply = AgentChatMessage.CreateStreamingAssistant();
            reply.ToolCalls.CollectionChanged += (_, _) =>
            {
                Assert.True(conversation.TrySetAgentAccess(AgentAccessMode.ReadOnly));
                Assert.False(conversation.TrySetAgentAccess(AgentAccessMode.Standard));
                Assert.Null(manager.CaptureFullAccess());
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.AskAsync(conversation, host.Ai, "request", reply, TestContext.Current.CancellationToken));
            reply.Complete();
            Assert.True(manager.TryGrantFullAccess(Assert.IsType<FullAccessRequest>(manager.CaptureFullAccess())));
            Assert.Null(conversation.AgentSession);
            Assert.Empty(host.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }
}
