using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

internal readonly record struct AgentSubmission(AgentChatMessage Question, string Input, string ModelPrompt, ParsedAgentSlashCommand? Slash);

/// <summary>仅存在于原对话的待发消息。握手完成前不写入模型上下文或可转交历史。</summary>
public sealed partial class PendingSend : ObservableObject
{
    private readonly Guid[] _bindings;
    private bool _confirming;

    internal PendingSend(AgentConversation session, AgentSubmission submission)
    {
        Submission = submission;
        _bindings = [.. session.Targets.Selected.Select(t => t.Id)];
        Status = Connecting(session);
    }

    [ObservableProperty]
    public partial string Status { get; private set; }

    [ObservableProperty]
    public partial bool IsConnecting { get; private set; } = true;

    [ObservableProperty]
    public partial bool CanRetry { get; private set; }

    [ObservableProperty]
    public partial string? Detail { get; private set; }

    public string ActionLabel => AppLangResources.Get(_confirming ? SendConfirm : SendRetry);

    internal AgentSubmission Submission { get; }
    internal AgentDestination RetryDestination { get; private set; }

    internal bool Matches(AgentConversation session)
    {
        var destination = Submission.Question.Destination;
        var sameModel = !session.Disposed && session.Id == destination.Conversation && session.Model == destination.Model && session.Settings?.Revision == destination.ServiceRevision;
        return sameModel && _bindings.SequenceEqual(session.Targets.Selected.Select(t => t.Id));
    }

    internal async Task<bool> ConnectAsync(AgentConversation session)
    {
        CanRetry = false;
        Detail = null;
        IsConnecting = true;
        Status = Connecting(session);
        try
        {
            if (!await session.Targets.PrepareAsync())
            {
                Fail(AppLangResources.Format(SendReconnect, session.Targets.Label), session);
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            Fail(AppLangResources.Get(ConnectionCanceled), session);
            return false;
        }
        catch (Exception ex)
        {
            var reason = SshSessionService.ConnectionFailureReason(ex);
            if (reason != ex.Message)
            {
                Detail = SensitiveDataRedactor.Redact(ex.Message);
            }
            Fail(AppLangResources.Format(SendConnectionFailed, session.Targets.Label, SensitiveDataRedactor.Redact(reason)), session);
            return false;
        }

        // 首次登录也会换代。文字可以交付给原绑定，图片和转交内容仍需用户核对接收方。
        var question = Submission.Question;
        if ((question.Images.Count != 0 || question.Text != Submission.Input) && session.Destination != question.Destination)
        {
            _confirming = true;
            OnPropertyChanged(nameof(ActionLabel));
            Fail(AppLangResources.Format(SendConfirmContent, $"{session.Targets.Label} · {session.ModelLabel}"), session);
            return false;
        }
        return true;
    }

    internal void Retire() => CanRetry = false;

    internal void Fail(string status, AgentConversation? retryOn = null)
    {
        Status = status;
        IsConnecting = false;
        if (retryOn is not null && Matches(retryOn))
        {
            RetryDestination = retryOn.Destination;
            CanRetry = true;
        }
        else
        {
            CanRetry = false;
        }
    }

    private static string Connecting(AgentConversation session) => AppLangResources.Format(ConnectingToHost, session.Targets.Label);
}
