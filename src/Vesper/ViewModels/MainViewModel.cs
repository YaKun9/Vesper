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
/// 主工作区负责主机、广播开关以及按选中的 <see cref="AgentConversation"/>
/// 编排 AI 对话、斜杠命令与工具审批流程（焦点、键盘隧道拦截与 Dock 布局操作归 <c>MainView</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>广播输入边界</b>：广播状态统一归 <see cref="SessionManager.IsBroadcastEnabled"/> 管理，仅作用于终端键盘/文本输入路由；
/// AI 工具调用与待审批命令回填（<c>InjectPendingToTerminal</c>）始终严格限定在单个目标会话，绝不随广播扩散到其他主机。
/// </para>
/// <para>
/// <b>多对话并发与审批编排</b>：发送、斜杠执行与审批命令由所有对话共用，均开启 <c>AllowConcurrentExecutions = true</c>，
/// 按各自会话的 <see cref="AgentConversation.IsAgentBusy"/> 与 <see cref="AgentConversation.HasPendingApproval"/> 独立门控，
/// 避免一个对话运行 AI 回合时阻塞其余对话。会话存在挂起审批时禁止发起新模型回合（仅放行本地 <c>/clear</c> 重置），
/// 并在审批入口捕获 <see cref="AgentConversation"/> 与 <see cref="PendingApprovalItem"/> 快照交给
/// <see cref="OpsAgentService.ResolveApprovalAsync"/> 做引用级防串会话校验。
/// </para>
/// </remarks>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly OpsAgentService _agent;
    private List<HostProfile> _hosts;
    private HostProfile? _selectedHost;
    private AgentConversation? _observedAgentSession;

    public MainViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        SessionManager = sessionManager;
        _agent = agent;
        Composer = new AgentComposerViewModel(sessionManager, agent);
        Conversations.PropertyChanged += OnConversationChanged;
        BindConversation();

        _hosts = [.. AppSettings.Current.Hosts];
        HostList = new HostListViewModel(sessionManager, _hosts, PersistHostsAndVault);
        _selectedHost = _hosts.FirstOrDefault();
        SessionManager.PropertyChanged += OnSessionManagerPropertyChanged;
        SessionManager.SessionStateChanged += _ => QuickConnectHostCommand.NotifyCanExecuteChanged();
        Workspace = new AiWorkspace(this);
        if (!Workspace.Active)
        {
            SessionManager.CreateSession(_selectedHost ?? new HostProfile(), activate: true);
        }
    }

    public SessionManager SessionManager { get; }

    public AgentConversationManager Conversations => SessionManager.Conversations;

    public AiWorkspace Workspace { get; }

    public HostListViewModel HostList { get; }

    public AgentComposerViewModel Composer { get; }

    internal Task AnalyzeRemoteLogAsync(SshSessionService session, SftpWorkspace workspace, string path, LogRecipient recipient, CancellationToken ct)
    {
        return RemoteLogAnalysis.StartAsync(SessionManager, _agent, session, workspace, path, recipient, ct);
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

    internal GlobalSettingsViewModel CreateGlobalSettings() => new(this, SessionManager);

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
            if (!host.HasSameTarget(original))
            {
                Conversations.RemoveTarget(original);
            }
            // 改回曾用的端点时，仍打开的旧标签也要同步本次保存的凭据和重连设置。
            foreach (var session in SessionManager.AllSessions)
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

        Conversations.RemoveTarget(host);
        foreach (var session in SessionManager.AllSessions.Where(s => s.HasSameTarget(host)))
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

    internal void RefreshAgentCommands()
    {
        Composer.RefreshState();
        CancelAgentTurnCommand.NotifyCanExecuteChanged();
        ApprovePendingCommand.NotifyCanExecuteChanged();
        RejectPendingCommand.NotifyCanExecuteChanged();
    }

    private static bool TryInject(AgentConversation session, PendingApprovalItem item)
    {
        if (!item.CanInject || item.Target is not { } target || target.Terminal.AgentConnectionId is not { } id || item.ConnectionId != id)
        {
            return false;
        }
        // 断连会同步撤销审批。写入前复核原审批，传输层再按原连接代际定位 PTY。
        return ReferenceEquals(session.PendingApproval, item) && target.Terminal.WriteToStream(id, Encoding.UTF8.GetBytes(item.CommandPreview));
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

    private void OnSessionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SessionManager.ActiveSession))
        {
            return;
        }

        HostList.RefreshActiveHost();
    }

    private void OnConversationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentConversationManager.Current))
        {
            BindConversation();
        }
    }

    private void BindConversation()
    {
        _observedAgentSession?.PropertyChanged -= OnAgentSessionPropertyChanged;
        _observedAgentSession = Conversations.Current;
        _observedAgentSession.PropertyChanged += OnAgentSessionPropertyChanged;
        Composer.Bind(_observedAgentSession);
        RefreshAgentCommands();
    }

    private void OnAgentSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentConversation.IsConnected))
        {
            Composer.ConnectionChanged();
        }
        if (e.PropertyName is nameof(AgentConversation.IsAgentBusy) or nameof(AgentConversation.PendingApproval) or nameof(AgentConversation.IsConnected) or nameof(AgentConversation.AgentAccess) or nameof(AgentConversation.ModelLabel))
        {
            RefreshAgentCommands();
        }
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

    private bool CanResolveApproval() => Conversations.Current is { IsAgentBusy: false, HasPendingApproval: true, Plan.Paused: false };

    [RelayCommand(CanExecute = nameof(CanResolveApproval), AllowConcurrentExecutions = true)]
    private async Task ApprovePendingAsync()
    {
        var session = Conversations.Current;
        if (session.PendingApproval is not { } item || session.IsAgentBusy)
        {
            return;
        }

        await ResolveApprovalTurnAsync(session, item, approved: true);
    }

    [RelayCommand(CanExecute = nameof(CanResolveApproval), AllowConcurrentExecutions = true)]
    private async Task RejectPendingAsync()
    {
        var session = Conversations.Current;
        if (session.PendingApproval is not { } item || session.IsAgentBusy)
        {
            return;
        }

        await ResolveApprovalTurnAsync(session, item, approved: false);
    }

    private bool CanCancelAgentTurn() => Conversations.Current is { CanStopAgent: true };

    [RelayCommand(CanExecute = nameof(CanCancelAgentTurn))]
    private void CancelAgentTurn() => Conversations.Current.CancelAgentTurn();

    [RelayCommand]
    private void InjectPendingToTerminal()
    {
        var session = Conversations.Current;
        if (session.PendingApproval is not { } item)
        {
            return;
        }

        // 回填直接键入 PTY，不能包含换行等控制字符，否则可能未经确认就执行。
        if (!TryInject(session, item))
        {
            SessionManager.AppendLog(session.HostName, AppLangResources.Get(AppLangResourceKind.CommandInsertRefused), LogLevel.Warning);
            return;
        }

        SessionManager.AppendLog(session.HostName, AppLangResources.Format(AppLangResourceKind.CommandInserted, item.ToolName), LogLevel.Info);
    }

    private async Task ResolveApprovalTurnAsync(AgentConversation session, PendingApprovalItem item, bool approved)
    {
        session.IsAgentBusy = true;
        if (item.IsMcp)
        {
            var decision = approved ? AppLangResourceKind.CommandApproved : AppLangResourceKind.CommandRejected;
            session.ChatMessages.Add(AgentChatMessage.CreateNotice(AppLangResources.Format(decision, $"{item.Source} · {item.ToolName}")));
        }
        else
        {
            session.ChatMessages.Add(CreateApprovalNotice(item.CommandPreview, approved));
        }

        var assistantMessage = AgentChatMessage.CreateStreamingAssistant();
        if (!item.HasNext)
        {
            session.ChatMessages.Add(assistantMessage);
        }
        var settings = session.Settings!;
        var state = HistoryState.Completed;
        session.Records.Begin(null);
        var includesImages = session.HasImageHistory;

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
            state = HistoryState.Stopped;
            assistantMessage.AppendDelta($"\n\n> {AppLangResources.Get(AppLangResourceKind.TurnCanceled)}\n");
        }
        catch (Exception ex)
        {
            state = HistoryState.Failed;
            var error = AppLangResources.Get(AppLangResourceKind.ApprovalResumeError);
            var detail = includesImages ? AppLangResources.Get(AppLangResourceKind.ImageTurnFailed) : SensitiveDataRedactor.RedactModelError(ex, settings.ApiKey);
            assistantMessage.AppendDelta($"\n\n> **{error}**: {detail}\n");
            SessionManager.AppendLog(session.HostName, AppLangResources.Format(AppLangResourceKind.ApprovalResumeFailed, detail), LogLevel.Error);
        }
        finally
        {
            assistantMessage.Complete();
            session.Records.Finish(item.HasNext ? null : assistantMessage, state);
            session.Plan.FinishTurn(state);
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
