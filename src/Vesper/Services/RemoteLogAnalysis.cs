using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;

namespace Vesper.Services;

/// <summary>
/// 文件中的内容不可信。单次分析不携带历史会话、不注册工具，结果只显示在原标签页。
/// </summary>
internal static class RemoteLogAnalysis
{
    internal static async Task StartAsync(SessionManager manager, SshSessionService session, SftpWorkspace workspace, string path, CancellationToken ct)
    {
        EnsureAvailable(manager, session, workspace);
        var settings = AppSettings.Current.Ai;
        if (settings.ApiKey.IsBlank())
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiApiKeyRequired));
        }

        var redacted = await ReadRedactedAsync(workspace, path, ct);
        ct.ThrowIfCancellationRequested();
        EnsureAvailable(manager, session, workspace);
        if (!ReferenceEquals(settings, AppSettings.Current.Ai))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisSettingsChanged));
        }
        if (redacted.IsBlank())
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisEmpty));
        }

        // 原文不进入聊天记录、系统日志或后续工具上下文。文件窗口关闭后由聊天面板负责取消。
        var label = AppLangResources.Format(AppLangResourceKind.LogAnalysisTitle, SensitiveDataRedactor.Redact(Path.GetFileName(path)));
        manager.ActivateSession(session);
        var reply = AgentChatMessage.CreateStreamingAssistant();
        session.IsAgentBusy = true;
        session.ChatMessages.Add(AgentChatMessage.CreateStatic(AgentMessageRole.User, label));
        session.ChatMessages.Add(reply);
        _ = StreamAsync(session, settings, workspace, redacted, reply);
    }

    private static async Task<string> ReadRedactedAsync(SftpWorkspace workspace, string path, CancellationToken ct)
    {
        // 不将完整日志带回 UI 线程；脱敏完成后再复核回合、服务身份和文件连接代际。
        var text = await workspace.ReadLogAsync(path, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return SensitiveDataRedactor.Redact(text);
    }

    private static void EnsureAvailable(SessionManager manager, SshSessionService session, SftpWorkspace workspace)
    {
        if (!manager.Sessions.Contains(session) || !workspace.BelongsTo(session))
        {
            throw new RemoteFileException(RemoteFileFailure.Disconnected);
        }
        if (session.IsAgentBusy || session.HasPendingApproval)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisBusy));
        }
    }

    private static async Task StreamAsync(SshSessionService session, AiSettings settings, SftpWorkspace workspace, string text, AgentChatMessage reply)
    {
        using var turn = new CancellationTokenSource();
        try
        {
            session.RegisterAgentTurn(turn);
            // 先登记取消，再复核代际。断开和重连会同步作废已登记的回合。
            if (!workspace.BelongsTo(session))
            {
                throw new OperationCanceledException(turn.Token);
            }
            using var client = AiModelService.CreateClient(settings);
            ChatMessage[] messages =
            [
                new(ChatRole.System, AppLangResources.Get(AppLangResourceKind.LogAnalysisInstructions)),
                new(ChatRole.User, text),
            ];
            var received = false;
            await foreach (var update in client.GetStreamingResponseAsync(messages, cancellationToken: turn.Token))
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
