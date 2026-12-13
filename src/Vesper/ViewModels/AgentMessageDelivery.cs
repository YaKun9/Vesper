using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

/// <summary>提交和重试共用可用性检查。等待连接后只向原对话交付，不读取下一条草稿的正文和图片。</summary>
internal sealed class AgentMessageDelivery(SessionManager manager, OpsAgentService agent)
{
    internal static AppLangResourceKind? Unavailable(AgentConversation session, AgentSlashCommand? command)
    {
        if (command?.Execution == AgentSlashExecution.ClearChat)
        {
            if (session.IsAgentBusy)
            {
                return ComposerBusy;
            }
            return session.Draft.HasAttachments ? ComposerRemoveImages : null;
        }
        if (session is { IsAgentBusy: true } or { HasPendingApproval: true })
        {
            return LogAnalysisBusy;
        }
        if (command?.Execution == AgentSlashExecution.Migration)
        {
            if (session.Plan.Paused || session.Draft.HasAttachments)
            {
                return session.Plan.Paused ? WorkspaceResumeCheck : ComposerRemoveImages;
            }
            return session.Plan.Migration.HasPair ? null : MigrationPickTargets;
        }
        if (session.Targets.Selected.Any(t => !t.Terminal.AgentTrusted))
        {
            return WorkspaceNotReady;
        }
        if (session.Plan.Paused || session.Targets.Selected.Any(t => t.Manual))
        {
            return WorkspaceResumeCheck;
        }
        if (session.Targets.Items.Count > 0 && !session.Targets.Any)
        {
            return WorkspaceMissing;
        }
        if (session.Plan.IsMigration && session.Plan.Migration.Blocker is { } blocker)
        {
            return blocker;
        }
        if (session.Targets.Multiple && command is { IsCustom: false })
        {
            return WorkspaceAmbiguous;
        }
        if (command?.RequiresConnection == true && session.InputConnectionId is null && !session.Targets.NeedsConnection)
        {
            return ComposerOffline;
        }
        if (command == AgentSlashCommands.Diagnose && session.Terminal is not { HasTerminal: true, HasDiagnosticOutput: true })
        {
            return ComposerNoOutput;
        }
        var ai = session.Settings;
        if (ai is null)
        {
            return session.Model is null ? ChooseChatModel : ChatModelUnavailable;
        }
        if (ai.Capabilities.Tools == false && command is { IsCustom: false })
        {
            return ChatToolsUnavailable;
        }
        return null;
    }

    internal Task SendAsync(AgentConversation session, AgentSubmission submission)
    {
        if (!session.Targets.NeedsConnection || session.Settings?.Capabilities.Tools == false)
        {
            return AskAsync(session, submission);
        }

        // 提交后输入框归下一条草稿。等待 SSH 和重试都只引用已提交的内容。
        var pending = new PendingSend(session, submission);
        var notice = AgentChatMessage.CreatePending(pending);
        session.ChatMessages.Add(submission.Question);
        session.ChatMessages.Add(notice);
        return DeliverAsync(session, notice);
    }

    internal Task RetryAsync(AgentConversation session, AgentChatMessage notice)
    {
        if (notice.Pending is not { CanRetry: true } pending || !session.CanChangeModel || !session.ChatMessages.Contains(notice))
        {
            return Task.CompletedTask;
        }
        if (pending.RetryDestination != session.Destination || !pending.Matches(session) || session.ChatMessages[^1] != notice)
        {
            pending.Fail(AppLangResources.Get(ChatQuestionChanged));
            return Task.CompletedTask;
        }
        if (Unavailable(session, pending.Submission.Slash?.Command) is { } reason)
        {
            pending.Fail(AppLangResources.Get(reason), session);
            return Task.CompletedTask;
        }
        return DeliverAsync(session, notice);
    }

    private async Task DeliverAsync(AgentConversation session, AgentChatMessage notice)
    {
        var pending = notice.Pending!;
        if (session.Targets.NeedsConnection && !await pending.ConnectAsync(session))
        {
            return;
        }
        if (!pending.Matches(session) || session.ChatMessages.LastOrDefault() != notice)
        {
            pending.Fail(AppLangResources.Get(ChatQuestionChanged));
            return;
        }
        if (session != manager.Conversations.Current)
        {
            pending.Fail(AppLangResources.Get(SendInterrupted), session);
            return;
        }
        var submission = pending.Submission;
        if (submission.Slash is { } slash && AgentSlashCommands.Parse(submission.Input) != slash)
        {
            pending.Fail(AppLangResources.Get(SendCommandChanged));
            return;
        }
        if (Unavailable(session, submission.Slash?.Command) is { } reason)
        {
            pending.Fail(AppLangResources.Get(reason), session);
            return;
        }
        submission.Question.Destination = session.Destination;
        await AskAsync(session, submission, notice);
    }

    private async Task AskAsync(AgentConversation session, AgentSubmission submission, AgentChatMessage? notice = null)
    {
        var (question, input, modelPrompt, slash) = submission;
        if (slash?.Command is { } command)
        {
            AgentSlashCommands.RecordUse(command);
        }
        // 阶段由明确的内置指令和本地演练决定。自然语言、用户模板和模型输出不能提升主机权限。
        if (!session.Plan.IsMigration)
        {
            session.Plan.SetStage(slash?.Command is { IsCustom: false } ? WorkStage.Diagnosis : WorkStage.Chat);
        }
        session.Skills.BeforeTurn(input);
        var authorization = session.Authorization;
        var settings = session.Settings!;
        var includesImages = question.Images.Count > 0 || session.HasImageHistory;
        session.IsAgentBusy = true;
        var state = HistoryState.Completed;
        session.Records.Begin(question);
        var answer = AgentChatMessage.CreateStreamingAssistant(question: question);
        if (notice is null)
        {
            session.ChatMessages.Add(question);
            session.ChatMessages.Add(answer);
        }
        else
        {
            session.ChatMessages[session.ChatMessages.IndexOf(notice)] = answer;
        }
        try
        {
            await agent.AskAsync(session, settings, modelPrompt, answer, question.Images, question.Destination.Connection, authorization);
        }
        catch (OperationCanceledException)
        {
            state = HistoryState.Stopped;
            question.CanRestore = question.Images.Count > 0;
            answer.AppendDelta($"\n\n> {AppLangResources.Get(TurnCanceled)}\n");
        }
        catch (Exception ex)
        {
            state = HistoryState.Failed;
            question.CanRestore = question.Images.Count > 0;
            var detail = includesImages && ex.Message != AppLangResources.Get(AiContextExceeded) && ex.Message != AppLangResources.Get(AiImagesUnavailable) ? AppLangResources.Get(ImageTurnFailed) : SensitiveDataRedactor.RedactModelError(ex, settings.ApiKey);
            answer.AppendDelta($"\n\n> **{AppLangResources.Get(TurnFailed)}**: {detail}\n");
            manager.AppendLog(session.HostName, AppLangResources.Format(AgentRequestFailed, detail), LogLevel.Error);
        }
        finally
        {
            answer.Complete();
            session.Records.Finish(answer, state);
            session.Plan.FinishTurn(state);
            session.IsAgentBusy = false;
        }
    }
}
