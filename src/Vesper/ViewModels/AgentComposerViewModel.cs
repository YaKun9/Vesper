using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Skills;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

/// <summary>输入框只操作当前对话的草稿，提交后由 AgentMessageDelivery 处理已确认的消息。</summary>
public sealed partial class AgentComposerViewModel : ObservableObject
{
    private readonly SessionManager _manager;
    private readonly AgentMessageDelivery _delivery;
    private AgentConversation _session;
    private AppLangResourceKind? _error;
    private ParsedAgentSlashCommand? _parseError;

    internal AgentComposerViewModel(SessionManager manager, OpsAgentService agent)
    {
        _manager = manager;
        _delivery = new AgentMessageDelivery(manager, agent);
        _session = manager.Conversations.Current;
        Draft = _session.Draft;
        Menu = new AgentCommandMenu(this);
        manager.Conversations.CatalogChanged += OnServiceChanged;
    }

    internal event Action? MigrationRequested;
    internal event Action<AgentDraft>? LeavingDraft;
    internal event Action<int, int, bool>? SelectionRequested;

    public AgentSkillSelection Skills => _session.Skills;
    public AgentImageDraft Images => Draft.Images;
    public AgentCommandMenu Menu { get; }

    public string Prompt
    {
        get => Draft.Text;
        set
        {
            value ??= string.Empty;
            if (Draft.Text.EqualsOrdinal(value))
            {
                return;
            }
            if (value.HasValue())
            {
                _manager.Conversations.Include(_session);
            }
            Draft.Text = value;
            OnPropertyChanged();
            if (_session.HasPendingApproval)
            {
                OnPropertyChanged(nameof(CanSubmitClear));
            }
            ShowError(null);
            Menu.InputChanged(value);
            SendCommand.NotifyCanExecuteChanged();
        }
    }

    public string Error
    {
        get
        {
            if (_error == ComposerTargetChanged)
            {
                return AppLangResources.Format(ComposerTargetChanged, Target, _session.Settings?.Model, _session.Settings?.Endpoint);
            }
            return _error is { } key ? AppLangResources.Get(key) : _parseError?.GetErrorText() ?? string.Empty;
        }
    }

    public bool CanSubmitClear => _session is { IsAgentBusy: false, HasPendingApproval: true } && Prompt.Trim().EqualsIgnoreCase(AgentSlashCommands.Clear.Text);

    public bool FullAccess => _session.AgentAccess == AgentAccessMode.Full;
    public string AccessLabel => _session.Targets.OnlyTarget?.AccessLabel ?? AppLangResources.Get(_session.Targets.Multiple ? WorkspaceAccess : ComposerStandard);

    public string Target => _session.Targets.Summary;

    public string SendTip
    {
        get
        {
            var label = AppLangResources.Get(AppLangResourceKind.Send);
            var ai = _session.Settings;
            if (Images.HasItems && ai is not null && !ai.Model.IsBlank() && AiModelService.TryGetEndpoint(ai.Endpoint, out var endpoint))
            {
                return $"{label} · {ai.Model} · {endpoint.Authority}";
            }
            return label;
        }
    }

    public bool HasHandoff => Draft.Handoff is not null;
    internal AgentDraft Draft { get; private set; }
    internal AgentDestination Destination => _session.Destination;

    internal void SetHandoff(string? text)
    {
        Draft.Handoff = text;
        Draft.Recipient = Destination;
        OnPropertyChanged(nameof(HasHandoff));
    }

    internal void Bind(AgentConversation session)
    {
        LeavingDraft?.Invoke(Draft);
        Images.PropertyChanged -= OnImagesChanged;
        _session = session;
        Draft = session.Draft;
        Images.PropertyChanged += OnImagesChanged;
        Menu.InputChanged(Draft.Text, restore: true);
        ShowError(null);
        OnPropertyChanged(nameof(Skills));
        OnPropertyChanged(nameof(Images));
        OnPropertyChanged(nameof(Prompt));
        OnPropertyChanged(nameof(Target));
        if (Images.HasItems)
        {
            Images.RefreshLanguage();
        }
        SelectionRequested?.Invoke(Draft.SelectionStart, Draft.SelectionEnd, false);
    }

    internal void RefreshState()
    {
        OnPropertyChanged(nameof(CanSubmitClear));
        OnPropertyChanged(nameof(HasHandoff));
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(AccessLabel));
        OnPropertyChanged(nameof(FullAccess));
        OnPropertyChanged(nameof(SendTip));
        Menu.Refresh();
        SendCommand.NotifyCanExecuteChanged();
        RunSlashCommand.NotifyCanExecuteChanged();
    }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(Target));
        Images.RefreshLanguage();
        RefreshState();
    }

    internal void SelectText(int start, int end) => SelectionRequested?.Invoke(start, end, true);

    internal void ShowError(AppLangResourceKind? key)
    {
        if (key == _error && _parseError is null)
        {
            return;
        }
        _error = key;
        _parseError = null;
        OnPropertyChanged(nameof(Error));
    }

    internal AppLangResourceKind? Unavailable(AgentSlashCommand? command) => AgentMessageDelivery.Unavailable(_session, command);

    // 选择器、剪贴板、拖入都在第一次异步读取前记住目标，后续追加不能刷新旧附件的授权。
    internal AgentDraft BeginImport()
    {
        _manager.Conversations.Include(_session);
        if (!Images.HasItems && !Images.RequestsPending)
        {
            Draft.Destination = Destination;
        }
        return Draft;
    }

    internal bool Contains(AgentImage image) => Images.Items.Contains(image) || _session.ChatMessages.Any(message => message.Images.Contains(image));

    internal void Restore(AgentChatMessage message)
    {
        if (!_session.ChatMessages.Contains(message))
        {
            return;
        }
        if (message.Question is { } question)
        {
            if (!_session.CanChangeModel)
            {
                ShowError(LogAnalysisBusy);
                return;
            }
            if (question.Destination != Destination)
            {
                ShowError(ChatQuestionChanged);
                return;
            }
            message = question;
        }
        else if (!message.CanRestore)
        {
            return;
        }
        if (!Draft.IsEmpty)
        {
            ShowError(ComposerKeepDraft);
            return;
        }
        Prompt = message.Text;
        Menu.Dismiss();
        if (message.Images.Count > 0)
        {
            Draft.Destination = message.Destination;
            Images.Restore(message.Images);
        }
        SelectText(Prompt.Length, Prompt.Length);
    }

    internal void ClearChat()
    {
        if (_session is not { IsAgentBusy: false } session)
        {
            return;
        }
        Menu.Dismiss();
        ShowError(null);
        session.ResetChat();
        _manager.AppendLog(session.HostName, AppLangResources.Get(ChatReset), LogLevel.Info);
        RefreshState();
    }

    internal void ConnectionChanged()
    {
        Menu.Dismiss();
        ShowError(null);
        RefreshState();
    }

    internal Task RetryAsync(AgentChatMessage notice) => _delivery.RetryAsync(_session, notice);

    private void OnServiceChanged()
    {
        ShowError(null);
        RefreshState();
    }

    private void OnImagesChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 每次导入状态变化都发布一次 CanSend，避免对同一批通知重复刷新命令与候选。
        if (e.PropertyName != nameof(Images.CanSend))
        {
            return;
        }
        SendCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SendTip));
        if (Menu.IsOpen)
        {
            Menu.Refresh();
        }
        if (_error == ComposerRemoveImages && !Draft.HasAttachments)
        {
            ShowError(null);
        }
    }

    private bool CanSend()
    {
        if (_session is { IsAgentBusy: true } || Images.RequestsPending || Images.Error.IsNotEmpty() || (Images.HasItems ? !Images.CanSend : Prompt.IsBlank()))
        {
            return false;
        }
        return !_session.HasPendingApproval || CanSubmitClear;
    }

    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    private Task SendAsync()
    {
        if (!CanSend())
        {
            return Task.CompletedTask;
        }
        return SubmitAsync(Prompt.Trim(), true);
    }

    private bool CanRunSlash(AgentSlashCommand? command) => command is not null && _session is not ({ IsAgentBusy: true } or { HasPendingApproval: true });

    [RelayCommand(CanExecute = nameof(CanRunSlash), AllowConcurrentExecutions = true)]
    private Task RunSlashAsync(AgentSlashCommand command) => SubmitAsync(command.Text, false);

    private Task SubmitAsync(string text, bool fromDraft)
    {
        var slash = AgentSlashCommands.Parse(text);
        if (fromDraft && Menu.IsOpen && slash is { Command: null })
        {
            Menu.Complete();
            return Task.CompletedTask;
        }
        Menu.Dismiss();
        if (slash is { Error: not null })
        {
            _error = null;
            _parseError = slash;
            OnPropertyChanged(nameof(Error));
            return Task.CompletedTask;
        }

        var command = slash?.Command;
        var reason = Unavailable(command);
        if (reason is null && command == AgentSlashCommands.Diagnose && _session.Terminal!.ReadTerminalTail().IsBlank())
        {
            reason = ComposerNoOutput;
        }
        ShowError(reason);
        if (reason.HasValue)
        {
            return Task.CompletedTask;
        }
        if (command?.Execution == AgentSlashExecution.Migration)
        {
            MigrationRequested?.Invoke();
            return Task.CompletedTask;
        }
        if (fromDraft && Images.HasItems && _session.Settings?.Capabilities.Images == false && command?.Execution != AgentSlashExecution.ClearChat)
        {
            ShowError(AiImagesUnavailable);
            return Task.CompletedTask;
        }
        var destination = Destination;
        if (fromDraft && HasHandoff && Draft.Recipient != destination)
        {
            SetHandoff(null);
            ShowError(HandoffChanged);
            return Task.CompletedTask;
        }
        if (fromDraft && Images.HasItems && Draft.Destination != destination)
        {
            Draft.Destination = destination;
            ShowError(ComposerTargetChanged);
            return Task.CompletedTask;
        }

        if (command?.Execution == AgentSlashExecution.ClearChat)
        {
            AgentSlashCommands.RecordUse(command);
            Prompt = string.Empty;
            ClearChat();
            return Task.CompletedTask;
        }

        var session = _session;
        _manager.Conversations.Include(session);
        var images = fromDraft ? Images.Take() : [];
        var handoff = fromDraft ? Draft.Handoff : null;
        var prefix = string.Empty;
        if (fromDraft)
        {
            Prompt = string.Empty;
        }
        if (handoff is not null)
        {
            prefix = $"{AppLangResources.Format(TransferMaterial, handoff)}\n\n";
            SetHandoff(null);
        }
        var question = AgentChatMessage.CreateQuestion(prefix + text, images, destination);
        var submission = new AgentSubmission(question, text, prefix + (slash?.CreateModelPrompt() ?? text), slash);
        return _delivery.SendAsync(session, submission);
    }
}
