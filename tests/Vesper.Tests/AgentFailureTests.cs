using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class AgentFailureTests
{
    [AvaloniaTheory]
    [InlineData("file-error")]
    [InlineData("command-error")]
    public async Task OfflineToolErrorsAreSanitizedBeforeTheNextModelRequest(string model)
    {
        await using var host = await LoopbackHost.StartAsync();
        host.Profile.Name = "TOKEN=synthetic-marker";
        host.Ai.Model = model;
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        var reply = AgentChatMessage.CreateStreamingAssistant();
        await agent.AskAsync(conversation, host.Ai, "request", reply, TestContext.Current.CancellationToken);
        reply.Complete();
        if (model == "command-error")
        {
            var pending = Assert.IsType<PendingApprovalItem>(conversation.PendingApproval);
            reply = AgentChatMessage.CreateStreamingAssistant();
            await agent.ResolveApprovalAsync(conversation, host.Ai, pending, true, reply, TestContext.Current.CancellationToken);
            reply.Complete();
        }
        Assert.Empty(host.Commands);
        Assert.Equal("safe", host.LogRequest);
        Assert.Null(conversation.PendingApproval);
    }

    [AvaloniaTheory]
    [InlineData("gateway-error")]
    [InlineData("resume-error")]
    public async Task GatewayErrorsCannotEchoCredentialsIntoChatOrLogs(string model)
    {
        await using var host = await LoopbackHost.StartAsync();
        host.Ai.Model = model;
        host.Ai.ApiKey = "local-fixture-key";
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        var original = AppSettings.Current.Ai;
        try
        {
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            main.Composer.Prompt = "request";
            await main.Composer.SendCommand.ExecuteAsync(null);
            if (model == "resume-error")
            {
                Assert.NotNull(conversation.PendingApproval);
                await main.RejectPendingCommand.ExecuteAsync(null);
            }
            var response = conversation.ChatMessages[^1];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!response.CanCopyResponse)
            {
                await Task.Delay(5, timeout.Token);
            }
            var log = manager.Logs.Last(item => item.IsError);
            foreach (var text in new[] { response.GetResponseMarkdown(), log.Message })
            {
                Assert.DoesNotContain("synthetic-marker", text, StringComparison.Ordinal);
                Assert.DoesNotContain(host.Ai.ApiKey, text, StringComparison.Ordinal);
            }
            Assert.Empty(host.Commands);
        }
        finally
        {
            AppSettings.Current.Ai = original;
        }
    }

    [AvaloniaFact]
    public async Task EvenRepublishedApprovalCannotReachAnotherConnection()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var session = manager.CreateSession(host.Profile);
        var conversation = manager.Conversations.For(session);
        await host.ConnectAsync(session);
        var message = AgentChatMessage.CreateStreamingAssistant();
        await agent.AskAsync(conversation, host.Ai, "request", message, TestContext.Current.CancellationToken);
        message.Complete();
        var pending = Assert.IsType<PendingApprovalItem>(conversation.PendingApproval);
        session.Disconnect();
        await host.ConnectAsync(session);
        Assert.Null(conversation.PendingApproval);

        // 模拟旧 UI 决定重入，单靠对象引用相等无法证明目标仍是原连接。
        using var stale = agent.RentClient(host.Ai);
        using var turn = new CancellationTokenSource();
        conversation.Execution.Register(turn);
        try
        {
            Assert.Throws<OperationCanceledException>(() => conversation.Execution.Publish(pending, stale));
            Assert.Null(conversation.PendingApproval);
        }
        finally
        {
            conversation.Execution.Unregister(turn);
        }
        var reply = AgentChatMessage.CreateStreamingAssistant();
        await Assert.ThrowsAsync<InvalidOperationException>(() => agent.ResolveApprovalAsync(conversation, host.Ai, pending, true, reply, TestContext.Current.CancellationToken));
        reply.Complete();
        Assert.Empty(host.Commands);
    }
}
