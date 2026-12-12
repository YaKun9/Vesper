using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

/// <summary>输入框只投影当前标签的草稿。打开候选、提交问题与审批续接分别处理。</summary>
public sealed partial class AgentComposerViewModel : ObservableObject
{
    private readonly SessionManager _manager;
    private readonly OpsAgentService _agent;
    private readonly Func<HostProfile> _selectedHost;
    private SshSessionService? _session;
    private AppLangResourceKind? _error;
    private ParsedAgentSlashCommand? _parseError;
    private long _serviceVersion;

    internal AgentComposerViewModel(SessionManager manager, OpsAgentService agent, Func<HostProfile> selectedHost)
    {
        _manager = manager;
        _agent = agent;
        _selectedHost = selectedHost;
        Draft = manager.UnboundDraft;
        Menu = new AgentCommandMenu(this);
        agent.ConfigurationChanged += OnServiceChanged;
    }

    internal event Action<AgentDraft>? LeavingDraft;
    internal event Action<int, int, bool>? SelectionRequested;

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
            Draft.Text = value;
            OnPropertyChanged();
            if (_session?.HasPendingApproval == true)
            {
                OnPropertyChanged(nameof(CanSubmitClear));
            }
            ShowError(null);
            Menu.InputChanged(value);
            SendCommand.NotifyCanExecuteChanged();
        }
    }

    public string Error => _error switch
    {
        ComposerTargetChanged => AppLangResources.Format(ComposerTargetChanged, Target, AppSettings.Current.Ai.Model, AppSettings.Current.Ai.Endpoint),
        { } key => AppLangResources.Get(key),
        null => _parseError?.GetErrorText() ?? string.Empty,
    };

    public bool CanSubmitClear => _session is { IsAgentBusy: false, HasPendingApproval: true } && Prompt.Trim().Equals(AgentSlashCommands.Clear.Text, StringComparison.OrdinalIgnoreCase);

    public bool FullAccess => _session?.AgentAccess == AgentAccessMode.Full;
    public string AccessLabel => AppLangResources.Get(_session?.AgentAccess switch
    {
        AgentAccessMode.ReadOnly => ComposerReadOnly,
        AgentAccessMode.Full => ComposerFull,
        _ => ComposerStandard,
    });

    public string Target => _session is null ? AppLangResources.Get(ComposerNoSession) : $"{_session.HostName} · {_session.EndpointSummary}";

    public string SendTip
    {
        get
        {
            var label = AppLangResources.Get(AppLangResourceKind.Send);
            var ai = AppSettings.Current.Ai;
            return Images.HasItems && !ai.Model.IsBlank() && AiModelService.TryGetEndpoint(ai.Endpoint, out var endpoint)
                ? $"{label} · {ai.Model} · {endpoint.Authority}"
                : label;
        }
    }

    internal AgentDraft Draft { get; private set; }
    private (long? Connection, long Service) Destination => (_session?.InputConnectionId, _serviceVersion);

    internal void Bind(SshSessionService? session)
    {
        LeavingDraft?.Invoke(Draft);
        Images.PropertyChanged -= OnImagesChanged;
        _session = session;
        Draft = session is null ? _manager.UnboundDraft : session.Draft ??= new AgentDraft();
        Images.PropertyChanged += OnImagesChanged;
        Menu.InputChanged(Draft.Text, restore: true);
        ShowError(null);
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

    internal AppLangResourceKind? Unavailable(AgentSlashCommand? command)
    {
        if (command?.Execution == AgentSlashExecution.ClearChat)
        {
            if (_session is null)
            {
                return ComposerNoSession;
            }
            return _session.IsAgentBusy ? ComposerBusy : Draft.HasAttachments ? ComposerRemoveImages : null;
        }
        if (_session is { IsAgentBusy: true } or { HasPendingApproval: true })
        {
            return LogAnalysisBusy;
        }
        if (command?.RequiresConnection == true && _session?.InputConnectionId is null)
        {
            return ComposerOffline;
        }
        if (command == AgentSlashCommands.Diagnose && _session?.HasDiagnosticOutput != true)
        {
            return ComposerNoOutput;
        }
        var ai = AppSettings.Current.Ai;
        if (ai.ApiKey.IsBlank())
        {
            return AiApiKeyRequired;
        }
        if (!AiModelService.TryGetEndpoint(ai.Endpoint, out _))
        {
            return AiInvalidEndpoint;
        }
        return ai.Model.IsBlank() ? AiEndpointAndModelRequired : null;
    }

    // 选择器、剪贴板、拖入都在第一次异步读取前记住目标，后续追加不能刷新旧附件的授权。
    internal AgentDraft BeginImport()
    {
        if (!Images.HasItems && !Images.RequestsPending)
        {
            Draft.Destination = Destination;
        }
        return Draft;
    }

    internal bool Contains(AgentImage image) => Images.Items.Contains(image) || _session?.ChatMessages.Any(message => message.Images.Contains(image)) == true;

    internal void Restore(AgentChatMessage message)
    {
        if (!message.CanRestore || _session?.ChatMessages.Contains(message) != true)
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
        Draft.Destination = message.Destination;
        Images.Restore(message.Images);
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
    }

    private void OnServiceChanged()
    {
        _serviceVersion++;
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
        return _session?.HasPendingApproval != true || CanSubmitClear;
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
        if (reason is null && command == AgentSlashCommands.Diagnose && _session!.ReadTerminalTail().IsBlank())
        {
            reason = ComposerNoOutput;
        }
        ShowError(reason);
        if (reason.HasValue)
        {
            return Task.CompletedTask;
        }
        var destination = Destination;
        if (fromDraft && Images.HasItems && Draft.Destination != destination)
        {
            Draft.Destination = destination;
            ShowError(ComposerTargetChanged);
            return Task.CompletedTask;
        }

        if (command is not null)
        {
            AgentSlashCommands.RecordUse(command);
            if (command.Execution == AgentSlashExecution.ClearChat)
            {
                Prompt = string.Empty;
                ClearChat();
                return Task.CompletedTask;
            }
        }

        var session = _session ?? _manager.StartConversation(_selectedHost());
        var authorization = session.Authorization;
        var settings = AppSettings.Current.Ai;
        var images = fromDraft ? Images.Take() : [];
        if (fromDraft)
        {
            Prompt = string.Empty;
        }
        var question = AgentChatMessage.CreateQuestion(text, images, destination);
        return AskAsync(session, question, slash?.CreateModelPrompt() ?? text, settings, authorization);
    }

    private async Task AskAsync(SshSessionService session, AgentChatMessage question, string modelPrompt, AiSettings settings, AgentAuthorization authorization)
    {
        var includesImages = question.Images.Count > 0 || session.HasImageHistory;
        session.IsAgentBusy = true;
        session.ChatMessages.Add(question);
        var answer = AgentChatMessage.CreateStreamingAssistant();
        session.ChatMessages.Add(answer);
        try
        {
            await _agent.AskAsync(session, settings, modelPrompt, answer, question.Images, question.Destination.Connection, authorization);
        }
        catch (OperationCanceledException)
        {
            question.CanRestore = question.Images.Count > 0;
            answer.AppendDelta($"\n\n> {AppLangResources.Get(TurnCanceled)}\n");
        }
        catch (Exception ex)
        {
            question.CanRestore = question.Images.Count > 0;
            var detail = includesImages ? AppLangResources.Get(ImageTurnFailed) : SensitiveDataRedactor.RedactModelError(ex, settings.ApiKey);
            answer.AppendDelta($"\n\n> **{AppLangResources.Get(TurnFailed)}**: {detail}\n");
            _manager.AppendLog(session.HostName, AppLangResources.Format(AgentRequestFailed, detail), LogLevel.Error);
        }
        finally
        {
            answer.Complete();
            session.IsAgentBusy = false;
        }
    }
}
