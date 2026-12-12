using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

/// <summary>
/// 主工作区视图模型：负责主机配置过滤与落盘、多会话广播开关，以及按活动 <see cref="SshSessionService"/>
/// 编排 AI 对话、斜杠命令与工具审批流程（焦点、键盘隧道拦截与 Dock 布局操作归 <c>MainView</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>广播输入边界</b>：广播状态统一归 <see cref="SessionManager.IsBroadcastEnabled"/> 管理，仅作用于终端键盘/文本输入路由；
/// AI 工具调用与待审批命令回填（<c>InjectPendingToTerminal</c>）始终严格限定在单个目标会话，绝不随广播扩散到其他主机。
/// </para>
/// <para>
/// <b>多标签页并发与审批编排</b>：发送、斜杠执行与审批命令由所有标签页共用，均开启 <c>AllowConcurrentExecutions = true</c>，
/// 按各自会话的 <see cref="SshSessionService.IsAgentBusy"/> 与 <see cref="SshSessionService.HasPendingApproval"/> 独立门控，
/// 避免一个标签页运行 AI 回合时阻塞其余标签页。会话存在挂起审批时禁止发起新模型回合（仅放行本地 <c>/clear</c> 重置），
/// 并在审批入口捕获 <see cref="SshSessionService"/> 与 <see cref="PendingApprovalItem"/> 快照交给
/// <see cref="OpsAgentService.ResolveApprovalAsync"/> 做引用级防串会话校验。
/// </para>
/// </remarks>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly OpsAgentService _agent;
    private List<HostProfile> _hosts;
    private HostProfile? _selectedHost;
    private SshSessionService? _observedAgentSession;
    private ParsedAgentSlashCommand? _agentSlashError;

    public MainViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        SessionManager = sessionManager;
        _agent = agent;

        _hosts = [.. AppSettings.Current.Hosts];
        HostList = new HostListViewModel(sessionManager, _hosts, PersistHostsAndVault);
        _selectedHost = _hosts.FirstOrDefault();
        SessionManager.PropertyChanged += OnSessionManagerPropertyChanged;
        SessionManager.SessionStateChanged += _ => QuickConnectHostCommand.NotifyCanExecuteChanged();
        SessionManager.CreateSession(_selectedHost ?? new HostProfile(), activate: true);
    }

    public SessionManager SessionManager { get; }

    public HostListViewModel HostList { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendAgentPromptCommand))]
    public partial string? AgentPrompt { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAgentSlashMenuOpen))]
    public partial IReadOnlyList<AgentSlashSuggestion> AgentSlashSuggestions { get; set; } = [];

    [ObservableProperty]
    public partial int SelectedAgentSlashIndex { get; set; } = -1;

    public bool IsAgentSlashMenuOpen => AgentSlashSuggestions.Count > 0;

    public string AgentSlashError => _agentSlashError?.GetErrorText() ?? string.Empty;

    internal Task AnalyzeRemoteLogAsync(SshSessionService session, SftpWorkspace workspace, string path, CancellationToken ct)
    {
        return RemoteLogAnalysis.StartAsync(SessionManager, session, workspace, path, ct);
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
            var selected = SelectedAgentSlashIndex >= 0 ? AgentSlashSuggestions[SelectedAgentSlashIndex].Command : null;
            RefreshAgentSlashSuggestions(selected);
        }
    }

    internal HostEditorViewModel CreateHostEditor(HostProfile? host)
    {
        var draft = host ?? new HostProfile
        {
            Name = AppLangResources.Format(AppLangResourceKind.NumberedHostName, _hosts.Count + 1),
            Group = HostList.SelectedGroup?.Name ?? string.Empty,
        };
        return new(this, host, draft);
    }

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

        if (original is not null)
        {
            // 改回曾用的端点时，仍打开的旧标签也要同步本次保存的凭据和重连设置。
            foreach (var session in SessionManager.Sessions)
            {
                if (session.HasSameTarget(host))
                {
                    session.RefreshSameTargetCredentials(host);
                }
                else if (session.HasSameTarget(original))
                {
                    session.DisableAutoReconnect();
                }
            }
        }

        _selectedHost = host;
        HostList.Reload(_hosts);
        SessionManager.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceHosts), AppLangResources.Format(AppLangResourceKind.HostSaved, host.Name, host.EndpointSummary), LogLevel.Success);
        return true;
    }

    internal bool DeleteHost(HostProfile host)
    {
        if (!PersistHostsAndVault([.. _hosts.Where(saved => saved != host)]))
        {
            return false;
        }

        foreach (var session in SessionManager.Sessions.Where(s => s.HasSameTarget(host)))
        {
            session.DisableAutoReconnect();
        }
        if (_selectedHost == host)
        {
            _selectedHost = _hosts.FirstOrDefault();
        }

        HostList.Reload(_hosts);
        SessionManager.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceHosts), AppLangResources.Format(AppLangResourceKind.HostDeleted, host.Name), LogLevel.Info);
        return true;
    }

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

    private static AgentChatMessage CreateApprovalNotice(string command, bool approved)
    {
        var normalized = command.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var lineCount = normalized.Split('\n').Length;
        if (lineCount == 1 && normalized.Length <= 64)
        {
            var singleDecision = approved ? AppLangResourceKind.CommandApproved : AppLangResourceKind.CommandRejected;
            return AgentChatMessage.CreateNotice(AppLangResources.Format(singleDecision, normalized));
        }

        var multiDecision = approved ? AppLangResourceKind.CommandApprovedMultiline : AppLangResourceKind.CommandRejectedMultiline;
        return AgentChatMessage.CreateNotice(AppLangResources.Format(multiDecision, lineCount), normalized);
    }

    partial void OnAgentPromptChanged(string? value)
    {
        SetAgentSlashError(null);
        RefreshAgentSlashSuggestions();
    }

    private void SetAgentSlashError(ParsedAgentSlashCommand? error)
    {
        _agentSlashError = error;
        OnPropertyChanged(nameof(AgentSlashError));
    }

    private void OnSessionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionManager.ActiveSession))
        {
            return;
        }

        HostList.RefreshActiveHost();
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

    [RelayCommand]
    private void SelectHost(HostListRow row)
    {
        if (row.IsBatchMode)
        {
            row.IsSelected = !row.IsSelected;
            return;
        }

        _selectedHost = row.Profile;
        SessionManager.ActivateHost(row.Profile);
    }

    private bool CanQuickConnectHost(HostProfile? host) => host is not null && !SessionManager.Sessions.Any(s => (s.IsConnecting || s.PreparingFiles) && s.HasSameTarget(host));

    [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanQuickConnectHost))]
    private Task QuickConnectHostAsync(HostProfile? host)
    {
        return host is not null && CanQuickConnectHost(host) ? ConnectHostAsync(host, forceNewTab: false) : Task.CompletedTask;
    }

    [RelayCommand]
    private void NewSessionTab()
    {
        var profile = _selectedHost ?? new HostProfile();
        SessionManager.CreateSession(profile, activate: true);
    }

    [RelayCommand]
    private void ToggleBroadcast() => SessionManager.IsBroadcastEnabled = !SessionManager.IsBroadcastEnabled;

    [RelayCommand]
    private void ClearLogs() => SessionManager.ClearLogs();

    private bool CanStartAgentTurn() => SessionManager.ActiveSession is null or { IsAgentBusy: false, HasPendingApproval: false };

    private bool CanSendAgentPrompt()
    {
        if (AgentPrompt.IsBlank())
        {
            return false;
        }

        if (CanStartAgentTurn())
        {
            return true;
        }

        // 存在挂起审批时禁止继续向模型发问，但放行本地 /clear 作为清空对话并作废审批的逃生口。
        return SessionManager.ActiveSession is { IsAgentBusy: false } &&
            AgentSlashCommands.Parse(AgentPrompt.Trim()) is { Command.Execution: AgentSlashExecution.ClearChat, Error: null };
    }

    // 命令实例由所有标签页共用；忙碌状态按会话判定，一个标签页的回合不阻塞别的标签页。
    [RelayCommand(CanExecute = nameof(CanSendAgentPrompt), AllowConcurrentExecutions = true)]
    private Task SendAgentPromptAsync()
    {
        var displayText = AgentPrompt?.Trim();
        return displayText.IsEmpty() ? Task.CompletedTask : ExecuteAgentInputAsync(displayText, fromComposer: true);
    }

    private bool CanRunAgentSlash(AgentSlashCommand? command)
    {
        return command?.Execution switch
        {
            AgentSlashExecution.ClearChat => SessionManager.ActiveSession is { IsAgentBusy: false },
            AgentSlashExecution.Model => CanStartAgentTurn(),
            _ => false,
        };
    }

    [RelayCommand(CanExecute = nameof(CanRunAgentSlash), AllowConcurrentExecutions = true)]
    private Task RunAgentSlashAsync(AgentSlashCommand? command)
    {
        return command is null ? Task.CompletedTask : ExecuteAgentInputAsync(command.Text, fromComposer: false);
    }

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

    private bool CanCancelAgentTurn() => SessionManager.ActiveSession is { CanStopAgent: true };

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

        // 回填直接键入 PTY，不能包含换行等控制字符，否则可能未经确认就执行。
        if (session.InputConnectionId is not { } id || item.ConnectionId != id || !ReferenceEquals(session.PendingApproval, item) || item.CommandPreview.Any(char.IsControl) ||
            !session.WriteToStream(id, Encoding.UTF8.GetBytes(item.CommandPreview)))
        {
            SessionManager.AppendLog(session.HostName, AppLangResources.Get(AppLangResourceKind.CommandInsertRefused), LogLevel.Warning);
            return;
        }

        SessionManager.AppendLog(session.HostName, AppLangResources.Format(AppLangResourceKind.CommandInserted, item.CommandPreview), LogLevel.Info);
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
        var settings = AppSettings.Current.Ai;

        try
        {
            await _agent.AskAsync(session, settings, modelPrompt, assistantMessage);
        }
        catch (OperationCanceledException)
        {
            assistantMessage.AppendDelta($"\n\n> {AppLangResources.Get(AppLangResourceKind.TurnCanceled)}\n");
        }
        catch (Exception ex)
        {
            var error = AppLangResources.Get(AppLangResourceKind.TurnFailed);
            var detail = SensitiveDataRedactor.RedactModelError(ex, settings.ApiKey);
            assistantMessage.AppendDelta($"\n\n> **{error}**: {detail}\n");
            SessionManager.AppendLog(session.HostName, AppLangResources.Format(AppLangResourceKind.AgentRequestFailed, detail), LogLevel.Error);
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
        if (!item.HasNext)
        {
            session.ChatMessages.Add(assistantMessage);
        }
        var settings = AppSettings.Current.Ai;

        try
        {
            await _agent.ResolveApprovalAsync(session, settings, item, approved, assistantMessage);
            if (item.HasNext)
            {
                // 先让卡片更新，再允许处理下一次决定。
                await Task.Yield();
            }
        }
        catch (OperationCanceledException)
        {
            assistantMessage.AppendDelta($"\n\n> {AppLangResources.Get(AppLangResourceKind.TurnCanceled)}\n");
        }
        catch (Exception ex)
        {
            var error = AppLangResources.Get(AppLangResourceKind.ApprovalResumeError);
            var detail = SensitiveDataRedactor.RedactModelError(ex, settings.ApiKey);
            assistantMessage.AppendDelta($"\n\n> **{error}**: {detail}\n");
            SessionManager.AppendLog(session.HostName, AppLangResources.Format(AppLangResourceKind.ApprovalResumeFailed, detail), LogLevel.Error);
        }
        finally
        {
            assistantMessage.Complete();
            session.IsAgentBusy = false;
        }
    }

    private bool PersistHostsAndVault(List<HostProfile> hosts)
    {
        var previous = AppSettings.Current.Hosts;
        AppSettings.Current.Hosts = hosts;
        try
        {
            // 先更新内存列表以触发凭据库与配置两阶段提交；任一步骤失败则回滚内存引用保持一致。
            AppSettings.Current.Save();
            _hosts = hosts;
            _selectedHost = hosts.FirstOrDefault(h => h.Id == _selectedHost?.Id) ?? _selectedHost;
            return true;
        }
        catch (Exception ex)
        {
            AppSettings.Current.Hosts = previous;
            SessionManager.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceSettings), AppLangResources.Format(AppLangResourceKind.SaveHostsFailedLog, ex.Message), LogLevel.Error);
            return false;
        }
    }
}
