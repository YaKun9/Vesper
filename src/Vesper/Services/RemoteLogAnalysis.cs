using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

/// <summary>
/// 文件中的内容不可信。单次分析不携带历史会话、不注册工具，结果只显示在原标签页。
/// </summary>
internal sealed record LogRecipient(AgentConversation Conversation, long Revision, long? Connection, AiSettings Settings)
{
    internal bool Matches(AgentConversation current) => ReferenceEquals(Conversation, current) &&
        Revision == current.Revision && Connection == current.InputConnectionId && current.Settings is { } model &&
        Settings.Reference == model.Reference && Settings.Revision == model.Revision && Settings.ReasoningEffort == model.ReasoningEffort;
}

internal static class RemoteLogAnalysis
{
    internal static async Task StartAsync(SessionManager manager, OpsAgentService agent, SshSessionService session, SftpWorkspace workspace, string path, CancellationToken ct)
    {
        var target = manager.Conversations.For(session);
        EnsureAvailable(manager, session, workspace, target);
        if (target.Settings is not { } settings)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiApiKeyRequired));
        }

        var recipient = new LogRecipient(target, target.Revision, target.InputConnectionId, settings);
        var redacted = await ReadRedactedAsync(workspace, path, ct);
        ct.ThrowIfCancellationRequested();
        EnsureAvailable(manager, session, workspace, target);
        if (!recipient.Matches(manager.Conversations.For(session)))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisSettingsChanged));
        }
        if (redacted.IsBlank())
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisEmpty));
        }

        // 原文不进入聊天记录、系统日志或后续工具上下文。文件窗口关闭后由聊天面板负责取消。
        var label = AppLangResources.Format(AppLangResourceKind.LogAnalysisTitle, SensitiveDataRedactor.Redact(Path.GetFileName(path)));
        manager.Conversations.Include(target);
        var reply = AgentChatMessage.CreateStreamingAssistant();
        target.IsAgentBusy = true;
        target.ChatMessages.Add(AgentChatMessage.CreateStatic(AgentMessageRole.User, label));
        target.ChatMessages.Add(reply);
        _ = StreamAsync(agent, target, settings, workspace, redacted, reply);
    }

    private static async Task<string> ReadRedactedAsync(SftpWorkspace workspace, string path, CancellationToken ct)
    {
        // 不将完整日志带回 UI 线程；脱敏完成后再复核回合、服务身份和文件连接代际。
        var text = await workspace.ReadLogAsync(path, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return SensitiveDataRedactor.Redact(text);
    }

    private static void EnsureAvailable(SessionManager manager, SshSessionService session, SftpWorkspace workspace, AgentConversation target)
    {
        if (!manager.Sessions.Contains(session) || !workspace.BelongsTo(session))
        {
            throw new RemoteFileException(RemoteFileFailure.Disconnected);
        }
        if (target.IsAgentBusy || target.HasPendingApproval)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisBusy));
        }
    }

    private static async Task StreamAsync(OpsAgentService agent, AgentConversation session, AiSettings settings, SftpWorkspace workspace, string text, AgentChatMessage reply)
    {
        using var turn = new CancellationTokenSource();
        try
        {
            session.RegisterAgentTurn(turn);
            // 先登记取消，再复核代际。断开和重连会同步作废已登记的回合。
            if (session.Terminal is not { } terminal || !workspace.BelongsTo(terminal))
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
            session.UnregisterAgentTurn(turn);
            reply.Complete();
            session.IsAgentBusy = false;
        }
    }
}
