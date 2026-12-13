using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

/// <summary>确认后使用原对话的具体绑定。多主机对话没有唯一终端，不能根据当前焦点反查。</summary>
internal sealed record LogRecipient(ConversationTarget Target, long Revision, long Generation, long? Connection, AiSettings Settings, AgentConversation Selection)
{
    internal AgentConversation Conversation => Target.Owner;

    internal bool Matches(SshSessionService session)
    {
        var current = Conversation.Manager.Current;
        // 切到其他终端不影响本次确认。在原终端改选其他对话时必须重新确认。
        if (current != Selection && current != Conversation && current.Targets.Selected.Any(item => item.Terminal == session))
        {
            return false;
        }
        var active = Target.Terminal == session && Target.IsSelected && !Target.Released && Generation == Target.Generation;
        if (!active || Revision != Conversation.Revision || Connection != session.AgentConnectionId || Conversation.Settings is not { } model)
        {
            return false;
        }
        return Settings.Reference == model.Reference && Settings.Revision == model.Revision && Settings.ReasoningEffort == model.ReasoningEffort;
    }
}

/// <summary>文件中的内容不可信。单次分析不携带历史会话、不注册工具，结果只显示在确认过的对话中。</summary>
internal static class RemoteLogAnalysis
{
    internal static async Task StartAsync(SessionManager manager, OpsAgentService agent, SshSessionService session, SftpWorkspace workspace, string path, LogRecipient recipient, CancellationToken ct)
    {
        var target = recipient.Conversation;
        EnsureAvailable(manager, session, workspace, recipient);
        var redacted = await ReadRedactedAsync(workspace, path, ct);
        ct.ThrowIfCancellationRequested();
        EnsureAvailable(manager, session, workspace, recipient);
        if (redacted.IsBlank())
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisEmpty));
        }

        // 原文不进入聊天记录、系统日志或后续工具上下文。文件窗口关闭后由聊天面板负责取消。
        var label = AppLangResources.Format(AppLangResourceKind.LogAnalysisTitle, SensitiveDataRedactor.Redact(Path.GetFileName(path)));
        manager.Conversations.Include(target);
        var reply = AgentChatMessage.CreateStreamingAssistant(record: false);
        target.IsAgentBusy = true;
        target.ChatMessages.Add(AgentChatMessage.CreateStatic(AgentMessageRole.User, label));
        target.ChatMessages.Add(reply);
        _ = StreamAsync(agent, recipient, workspace, redacted, reply);
    }

    private static async Task<string> ReadRedactedAsync(SftpWorkspace workspace, string path, CancellationToken ct)
    {
        // 不将完整日志带回 UI 线程；脱敏完成后再复核回合、服务身份和文件连接代际。
        var text = await workspace.ReadLogAsync(path, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return SensitiveDataRedactor.Redact(text);
    }

    private static void EnsureAvailable(SessionManager manager, SshSessionService session, SftpWorkspace workspace, LogRecipient recipient)
    {
        if (!manager.Sessions.Contains(session) || session.AgentConnectionId is null || session.ManualControl || !workspace.BelongsTo(session))
        {
            throw new RemoteFileException(RemoteFileFailure.Disconnected);
        }
        var target = recipient.Conversation;
        if (target.Manager != manager.Conversations || !recipient.Matches(session))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisSettingsChanged));
        }
        if (target.IsAgentBusy || target.HasPendingApproval)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisBusy));
        }
    }

    private static async Task StreamAsync(OpsAgentService agent, LogRecipient recipient, SftpWorkspace workspace, string text, AgentChatMessage reply)
    {
        var session = recipient.Conversation;
        var settings = recipient.Settings;
        var terminal = recipient.Target.Terminal;
        using var turn = new CancellationTokenSource();
        try
        {
            session.Execution.Register(turn);
            // 先登记取消，再复核代际。断开和重连会同步作废已登记的回合。
            if (terminal.ManualControl || !workspace.BelongsTo(terminal) || !recipient.Matches(terminal))
            {
                throw new OperationCanceledException(turn.Token);
            }
            using var lease = agent.RentClient(settings);
            ChatMessage[] messages =
            [
                new(ChatRole.System, AppLangResources.Get(AppLangResourceKind.LogAnalysisInstructions)),
                new(ChatRole.User, text),
            ];
            var received = false;
            await foreach (var update in lease.Client.GetStreamingResponseAsync(messages, AiRequestPolicy.Options(settings), turn.Token))
            {
                turn.Token.ThrowIfCancellationRequested();
                if (update.Text.IsNotEmpty())
                {
                    received = true;
                    reply.AppendDelta(update.Text);
                }
            }
            if (!received)
            {
                reply.AppendDelta(AppLangResources.Get(AppLangResourceKind.AiIncompleteResponse));
            }
        }
        catch (OperationCanceledException)
        {
            reply.AppendDelta($"\n\n> {AppLangResources.Get(AppLangResourceKind.TurnCanceled)}");
        }
        catch (Exception)
        {
            // 网关可能在错误详情中回显请求体。
            reply.AppendDelta($"\n\n> {AppLangResources.Get(AppLangResourceKind.LogAnalysisFailed)}");
        }
        finally
        {
            session.Execution.Unregister(turn);
            reply.Complete();
            session.IsAgentBusy = false;
        }
    }
}
