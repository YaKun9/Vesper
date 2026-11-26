using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly OpsAgentService _agent;
    private List<HostProfile> _hosts;
    private HostProfile? _selectedHost;
    private SshSessionService? _observedAgentSession;
    private ParsedAgentSlashCommand? _agentSlashError;

    public SessionManager SessionManager { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredHosts))]
    private string _hostSearch = string.Empty;

    public IEnumerable<HostProfile> FilteredHosts
    {
        get
        {
            var search = HostSearch.Trim();
            return _hosts.Where(host =>
                host.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                host.Tag.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                host.Host.Contains(search, StringComparison.OrdinalIgnoreCase));
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendAgentPromptCommand))]
    private string? _agentPrompt = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAgentSlashMenuOpen))]
    private IReadOnlyList<AgentSlashSuggestion> _agentSlashSuggestions = [];

    [ObservableProperty]
    private int _selectedAgentSlashIndex = -1;

    public bool IsAgentSlashMenuOpen => AgentSlashSuggestions.Count > 0;

    public string AgentSlashError => _agentSlashError?.GetErrorText() ?? string.Empty;

    partial void OnAgentPromptChanged(string? value)
    {
        SetAgentSlashError(null);
        RefreshAgentSlashSuggestions();
    }

    internal void RefreshAgentSlashSuggestions(AgentSlashCommand? selected = null)
    {
        var suggestions = AgentSlashCommands.GetSuggestions(AgentPrompt);
        AgentSlashSuggestions = suggestions;
        var index = Array.FindIndex(suggestions, suggestion => suggestion.Command == selected);
        SelectedAgentSlashIndex = suggestions.Length == 0 ? -1 : Math.Max(index, 0);
    }

    internal void DismissAgentSlashMenu()
    {
        AgentSlashSuggestions = [];
        SelectedAgentSlashIndex = -1;
    }

    internal void RefreshAgentSlashLanguage()
    {
        OnPropertyChanged(nameof(AgentSlashError));
        if (IsAgentSlashMenuOpen)
        {
            var selected = SelectedAgentSlashIndex >= 0
                ? AgentSlashSuggestions[SelectedAgentSlashIndex].Command
                : null;
            RefreshAgentSlashSuggestions(selected);
        }
    }

    private void SetAgentSlashError(ParsedAgentSlashCommand? error)
    {
        _agentSlashError = error;
        OnPropertyChanged(nameof(AgentSlashError));
    }

    public MainViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        SessionManager = sessionManager;
        _agent = agent;

        _hosts = [.. AppSettings.Current.Hosts];
        _selectedHost = _hosts.FirstOrDefault();
        SessionManager.PropertyChanged += OnSessionManagerPropertyChanged;
        SessionManager.CreateSession(_selectedHost ?? new HostProfile(), activate: true);
    }

    private void OnSessionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionManager.ActiveSession))
        {
            return;
        }

        _observedAgentSession?.PropertyChanged -= OnAgentSessionPropertyChanged;
        _observedAgentSession = SessionManager.ActiveSession;
        _observedAgentSession?.PropertyChanged += OnAgentSessionPropertyChanged;
        RefreshAgentCommands();
    }

    private void OnAgentSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SshSessionService.IsAgentBusy) or nameof(SshSessionService.PendingApproval))
        {
            RefreshAgentCommands();
        }
    }

    private void RefreshAgentCommands()
    {
        SendAgentPromptCommand.NotifyCanExecuteChanged();
        RunAgentSlashCommand.NotifyCanExecuteChanged();
        CancelAgentTurnCommand.NotifyCanExecuteChanged();
        ApprovePendingCommand.NotifyCanExecuteChanged();
        RejectPendingCommand.NotifyCanExecuteChanged();
    }

    internal HostEditorViewModel CreateHostEditor(HostProfile? host) =>
        new(this, host, host ?? new HostProfile
        {
            Name = AppLangResources.Format(AppLangResourceKind.NumberedHostName, _hosts.Count + 1)
        });

    internal GlobalSettingsViewModel CreateGlobalSettings() => new(SessionManager, _agent);

    internal bool SaveHost(HostProfile? original, HostProfile host)
    {
        var updated = _hosts.ToList();
        if (original is null)
        {
            updated.Add(host);
        }
        else
        {
            updated[updated.IndexOf(original)] = host;
        }

        if (!PersistHostsAndVault(updated))
        {
            return false;
        }

        _selectedHost = host;
        OnPropertyChanged(nameof(FilteredHosts));
        SessionManager.AppendLog(
            AppLangResources.Get(AppLangResourceKind.LogSourceHosts),
            AppLangResources.Format(AppLangResourceKind.HostSaved, host.Name, host.EndpointSummary),
            LogLevel.Success);
        return true;
    }

    internal bool DeleteHost(HostProfile host)
    {
        if (!PersistHostsAndVault(_hosts.Where(saved => saved != host).ToList()))
        {
            return false;
        }

        if (_selectedHost == host)
        {
            _selectedHost = _hosts.FirstOrDefault();
        }

        OnPropertyChanged(nameof(FilteredHosts));
        SessionManager.AppendLog(
            AppLangResources.Get(AppLangResourceKind.LogSourceHosts),
            AppLangResources.Format(AppLangResourceKind.HostDeleted, host.Name),
            LogLevel.Info);
        return true;
    }

    [RelayCommand]
    private Task QuickConnectHostAsync(HostProfile? host) =>
        host is null ? Task.CompletedTask : ConnectHostAsync(host, forceNewTab: false);

    internal async Task ConnectHostAsync(HostProfile host, bool forceNewTab)
    {
        _selectedHost = host;
        try
        {
            await SessionManager.ConnectHostAsync(host, forceNewTab);
        }
        catch (Exception)
        {
            // 连接异常已在 SshSessionService.ConnectAsync 内部写入终端与结构化日志。
        }
    }

    [RelayCommand]
    private void NewSessionTab()
    {
        var profile = _selectedHost ?? new HostProfile();
        SessionManager.CreateSession(profile, activate: true);
    }

    [RelayCommand]
    private void ToggleBroadcast() =>
        SessionManager.IsBroadcastEnabled = !SessionManager.IsBroadcastEnabled;

    [RelayCommand]
    private void ClearLogs() => SessionManager.ClearLogs();

    private bool CanStartAgentTurn() =>
        SessionManager.ActiveSession is null or { IsAgentBusy: false, HasPendingApproval: false };

    private bool CanSendAgentPrompt() => !string.IsNullOrWhiteSpace(AgentPrompt) &&
        (CanStartAgentTurn() ||
            (SessionManager.ActiveSession is { IsAgentBusy: false } &&
                AgentSlashCommands.Parse(AgentPrompt.Trim()) is
                { Command.Execution: AgentSlashExecution.ClearChat, Error: null }));

    [RelayCommand(CanExecute = nameof(CanSendAgentPrompt), AllowConcurrentExecutions = true)]
    private Task SendAgentPromptAsync()
    {
        var displayText = AgentPrompt?.Trim();
        return string.IsNullOrEmpty(displayText)
            ? Task.CompletedTask
            : ExecuteAgentInputAsync(displayText, fromComposer: true);
    }

    private bool CanRunAgentSlash(AgentSlashCommand? command) => command?.Execution switch
    {
        AgentSlashExecution.ClearChat => SessionManager.ActiveSession is { IsAgentBusy: false },
        AgentSlashExecution.Model => CanStartAgentTurn(),
        _ => false
    };

    [RelayCommand(CanExecute = nameof(CanRunAgentSlash), AllowConcurrentExecutions = true)]
    private Task RunAgentSlashAsync(AgentSlashCommand? command) => command is null
        ? Task.CompletedTask
        : ExecuteAgentInputAsync(command.Text, fromComposer: false);

    private Task ExecuteAgentInputAsync(string displayText, bool fromComposer)
    {
        var slash = AgentSlashCommands.Parse(displayText);
        if (slash is { Error: not null })
        {
            DismissAgentSlashMenu();
            SetAgentSlashError(slash);
            return Task.CompletedTask;
        }

        var command = slash?.Command;
        if (command is null ? !CanStartAgentTurn() : !CanRunAgentSlash(command))
        {
            return Task.CompletedTask;
        }

        DismissAgentSlashMenu();
        SetAgentSlashError(null);
        if (fromComposer)
        {
            AgentPrompt = string.Empty;
        }

        if (command?.Execution == AgentSlashExecution.ClearChat)
        {
            ClearAgentChat(SessionManager.ActiveSession!);
            return Task.CompletedTask;
        }

        var modelPrompt = slash is { Command.Prompt: { } prompt } ? slash.CreateModelPrompt(prompt) : displayText;
        return ExecuteAgentTurnAsync(EnsureTargetSession(), displayText, modelPrompt);
    }

    private bool CanResolveApproval() => SessionManager.ActiveSession is { IsAgentBusy: false, HasPendingApproval: true };

    [RelayCommand(CanExecute = nameof(CanResolveApproval), AllowConcurrentExecutions = true)]
    private async Task ApprovePendingAsync()
    {
        var session = SessionManager.ActiveSession;
        if (session?.PendingApproval is not { } item || session.IsAgentBusy)
        {
            return;
        }

        await ResolveApprovalTurnAsync(session, item, approved: true);
    }

    [RelayCommand(CanExecute = nameof(CanResolveApproval), AllowConcurrentExecutions = true)]
    private async Task RejectPendingAsync()
    {
        var session = SessionManager.ActiveSession;
        if (session?.PendingApproval is not { } item || session.IsAgentBusy)
        {
            return;
        }

        await ResolveApprovalTurnAsync(session, item, approved: false);
    }

    private bool CanCancelAgentTurn() => SessionManager.ActiveSession is { IsAgentBusy: true };

    [RelayCommand(CanExecute = nameof(CanCancelAgentTurn))]
    private void CancelAgentTurn() => SessionManager.ActiveSession?.CancelAgentTurn();

    [RelayCommand]
    private void InjectPendingToTerminal()
    {
        var session = SessionManager.ActiveSession;
        if (session?.PendingApproval is not { } item)
        {
            return;
        }

        if (!session.IsConnected || item.CommandPreview.Any(char.IsControl))
        {
            SessionManager.AppendLog(
                session.HostName, AppLangResources.Get(AppLangResourceKind.CommandInsertRefused), LogLevel.Warning);
            return;
        }

        session.SendText(item.CommandPreview);
        SessionManager.AppendLog(
            session.HostName,
            AppLangResources.Format(AppLangResourceKind.CommandInserted, item.CommandPreview),
            LogLevel.Info);
    }

    private void ClearAgentChat(SshSessionService session)
    {
        session.ResetChat();
        SessionManager.AppendLog(session.HostName, AppLangResources.Get(AppLangResourceKind.ChatReset), LogLevel.Info);
    }

    private SshSessionService EnsureTargetSession()
    {
        if (SessionManager.ActiveSession is { } active)
        {
            return active;
        }

        var profile = _selectedHost ?? new HostProfile();
        return SessionManager.CreateSession(profile, activate: true);
    }

    private async Task ExecuteAgentTurnAsync(SshSessionService session, string displayText, string modelPrompt)
    {
        if (session.IsAgentBusy || session.HasPendingApproval)
        {
            return;
        }

        session.IsAgentBusy = true;

        session.ChatMessages.Add(AgentChatMessage.CreateStatic(AgentMessageRole.User, displayText));

        var assistantMessage = AgentChatMessage.CreateStreamingAssistant();
        session.ChatMessages.Add(assistantMessage);

        try
        {
            await _agent.AskAsync(
                session,
                AppSettings.Current.Ai,
                modelPrompt,
                assistantMessage);
        }
        catch (OperationCanceledException)
        {
            assistantMessage.AppendDelta($"\n\n> {AppLangResources.Get(AppLangResourceKind.TurnCanceled)}\n");
        }
        catch (Exception ex)
        {
            var error = AppLangResources.Get(AppLangResourceKind.TurnFailed);
            assistantMessage.AppendDelta($"\n\n> **{error}**: {ex.Message}\n");
            SessionManager.AppendLog(
                session.HostName,
                AppLangResources.Format(AppLangResourceKind.AgentRequestFailed, ex.Message),
                LogLevel.Error);
        }
        finally
        {
            assistantMessage.Complete();
            session.IsAgentBusy = false;
        }
    }

    private async Task ResolveApprovalTurnAsync(SshSessionService session, PendingApprovalItem item, bool approved)
    {
        session.IsAgentBusy = true;
        session.ChatMessages.Add(CreateApprovalNotice(item.CommandPreview, approved));

        var assistantMessage = AgentChatMessage.CreateStreamingAssistant();
        session.ChatMessages.Add(assistantMessage);

        try
        {
            await _agent.ResolveApprovalAsync(
                session,
                AppSettings.Current.Ai,
                item,
                approved,
                assistantMessage);
        }
        catch (OperationCanceledException)
        {
            assistantMessage.AppendDelta($"\n\n> {AppLangResources.Get(AppLangResourceKind.TurnCanceled)}\n");
        }
        catch (Exception ex)
        {
            var error = AppLangResources.Get(AppLangResourceKind.ApprovalResumeError);
            assistantMessage.AppendDelta($"\n\n> **{error}**: {ex.Message}\n");
            SessionManager.AppendLog(
                session.HostName,
                AppLangResources.Format(AppLangResourceKind.ApprovalResumeFailed, ex.Message),
                LogLevel.Error);
        }
        finally
        {
            assistantMessage.Complete();
            session.IsAgentBusy = false;
        }
    }

    private static AgentChatMessage CreateApprovalNotice(string command, bool approved)
    {
        var normalized = command.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var lineCount = normalized.Split('\n').Length;
        if (lineCount == 1 && normalized.Length <= 64)
        {
            var singleDecision = approved ? AppLangResourceKind.CommandApproved : AppLangResourceKind.CommandRejected;
            return AgentChatMessage.CreateNotice(AppLangResources.Format(singleDecision, normalized));
        }

        var multiDecision = approved
            ? AppLangResourceKind.CommandApprovedMultiline
            : AppLangResourceKind.CommandRejectedMultiline;
        return AgentChatMessage.CreateNotice(AppLangResources.Format(multiDecision, lineCount), normalized);
    }

    private bool PersistHostsAndVault(List<HostProfile> hosts)
    {
        var previous = AppSettings.Current.Hosts;
        AppSettings.Current.Hosts = hosts;
        try
        {
            AppSettings.Current.Save();
            _hosts = hosts;
            return true;
        }
        catch (Exception ex)
        {
            AppSettings.Current.Hosts = previous;
            SessionManager.AppendLog(
                AppLangResources.Get(AppLangResourceKind.LogSourceSettings),
                AppLangResources.Format(AppLangResourceKind.SaveHostsFailedLog, ex.Message),
                LogLevel.Error);
            return false;
        }
    }
}
