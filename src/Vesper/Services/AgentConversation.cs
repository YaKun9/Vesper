using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Agents.AI;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Services;

/// <summary>一个对话独占草稿、模型上下文和审批。终端只在显式绑定期间提供执行通道。</summary>
public sealed partial class AgentConversation : ObservableObject, IDisposable
{
    private readonly Lock _agentLock = new();
    private bool _disposed;
    private AgentDraft? _draft;
    private ConversationTarget? _target;
    private AiClientLease? _approvalLease;
    private CancellationTokenSource? _agentTurnCts;
    private PendingApprovalItem? _pendingApproval;
    private AgentAuthorization _authorization = new(AgentAccessMode.Standard);
    private AgentSession? _agentSession;
    private bool _incompleteAgentSession;
    private volatile bool _hasImageHistory;

    internal AgentConversation(AgentConversationManager manager, SshSessionService? terminal, ConversationHistory? history = null)
    {
        Manager = manager;
        Id = history?.Id ?? Guid.NewGuid();
        var saved = history?.Snapshot;
        Listed = history is not null;
        Named = saved?.Named == true;
        Title = saved?.Title ?? AppLangResources.Get(AppLangResourceKind.NewConversation);
        Model = saved is null ? AppSettings.Current.Ai.DefaultModel : saved is { ServiceId: { } service, ModelId: { } model } ? new AiModelRef(service, model) : null;
        Reasoning = saved?.Reasoning;
        ValidateReasoning();
        HostId = saved?.HostId;
        Archived = saved?.Archived == true;
        Pinned = saved?.Pinned == true;
        Records = new ConversationRecords(this, history);
        SetTerminal(terminal);
        ChatMessages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasChatMessages));
    }

    public Guid Id { get; }
    public string HostName => Terminal?.HostName ?? AppLangResources.Get(HostId is null ? AppLangResourceKind.PureChat : AppLangResourceKind.ConversationDisconnected);
    public string EndpointSummary => Terminal?.EndpointSummary ?? string.Empty;
    public SshSessionService? Terminal => _target?.Terminal;
    public bool HasTarget => Terminal is not null;
    public bool CanUseTools => HasTarget && Settings?.Capabilities.Tools != false;
    public bool IsConnected => InputConnectionId.HasValue;
    [ObservableProperty]
    public partial string Title { get; internal set; }
    public bool Archived { get; internal set; }
    public bool Pinned { get; internal set; }
    public ConversationRecords Records { get; }
    public string ModelLabel
    {
        get
        {
            if (Settings is not { } selected)
            {
                return AppLangResources.Get(Model is null ? AppLangResourceKind.ChooseChatModel : AppLangResourceKind.ChatModelUnavailable);
            }
            var duplicate = AppSettings.Current.Ai.Services.Exists(service => service.Enabled && service.ServiceId != selected.ServiceId &&
                service.Models.Exists(model => model.Enabled && model.DisplayName.EqualsIgnoreCase(selected.DisplayName)));
            return duplicate ? $"{selected.ServiceName} · {selected.DisplayName}" : selected.DisplayName;
        }
    }
    public bool CanChangeModel => CanElevate && !_disposed;
    public ObservableCollection<AgentChatMessage> ChatMessages { get; } = [];

    public bool HasChatMessages => ChatMessages.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStopAgent))]
    [NotifyPropertyChangedFor(nameof(CanChangeModel))]
    [NotifyPropertyChangedFor(nameof(CanGrantFullAccess))]
    [NotifyPropertyChangedFor(nameof(CanSelectStandard))]
    public partial bool IsAgentBusy { get; set; }

    public bool CanStopAgent => IsAgentBusy || HasPendingApproval;

    public AgentAccessMode AgentAccess => Authorization.Mode;
    public bool CanGrantFullAccess => AgentAccess != AgentAccessMode.Full && InputConnectionId.HasValue && CanElevate && Settings is { Capabilities.Tools: not false };
    public bool CanSelectStandard => AgentAccess != AgentAccessMode.ReadOnly || CanElevate;

    public PendingApprovalItem? PendingApproval
    {
        get { lock (_agentLock) { return _pendingApproval; } }
        internal set
        {
            lock (_agentLock)
            {
                if (value is not null)
                {
                    // 与连接失效共用 _agentLock，防止已取消的回合在审批清空后重新写回。
                    _agentTurnCts?.Token.ThrowIfCancellationRequested();
                    if (value.Conversation != this || value.Authorization != _authorization || _authorization.Mode != AgentAccessMode.Standard)
                    {
                        return;
                    }
                }
                if (Equals(_pendingApproval, value))
                {
                    return;
                }
                _pendingApproval = value;
            }
            NotifyApprovalChanged();
        }
    }

    public bool HasPendingApproval => PendingApproval is not null;

    public string PendingApprovalRisk
    {
        get
        {
            if (PendingApproval is not { } approval)
            {
                return string.Empty;
            }

            var risk = AppLangResources.Format(AppLangResourceKind.ApprovalRiskSummary, AppLangResources.Get(approval.RiskLevel), approval.ToolName, HostName, EndpointSummary);
            return approval.Count == 1 ? risk : AppLangResources.Format(AppLangResourceKind.ApprovalProgress, risk, approval.Number, approval.Count);
        }
    }

    public string PendingApprovalCommand => PendingApproval?.CommandPreview ?? string.Empty;

    public string PendingApprovalReason => PendingApproval?.Reason ?? string.Empty;
    public bool IsPendingApprovalHighRisk => PendingApproval?.RiskLevel == AppLangResourceKind.HighRisk;
    public bool CanInjectPendingApproval => PendingApproval is { } item && !item.CommandPreview.Any(char.IsControl);
    internal string? HostId { get; private set; }
    internal AgentConversationManager Manager { get; }
    internal AgentDraft Draft => _draft ??= new AgentDraft();
    internal bool HasImageHistory => _hasImageHistory;
    internal long? InputConnectionId => Terminal?.InputConnectionId;
    internal bool Named { get; set; }
    internal Guid BindingId => _target?.Id ?? Guid.Empty;
    internal long Revision { get; private set; }
    internal bool Listed { get; private set; }

    internal AiModelRef? Model { get => Listed ? field : AppSettings.Current.Ai.DefaultModel; private set; }
    internal string? Reasoning { get; private set; }
    internal AiSettings? Settings
    {
        get
        {
            var snapshot = AppSettings.Current.Ai.Resolve(Model);
            snapshot?.ReasoningEffort = Reasoning;
            return snapshot;
        }
    }

    internal AgentAuthorization Authorization
    {
        get { lock (_agentLock) { return _authorization; } }
    }

    internal AgentSession? AgentSession
    {
        get { lock (_agentLock) { return _agentSession; } }
        set
        {
            lock (_agentLock)
            {
                _agentTurnCts?.Token.ThrowIfCancellationRequested();
                _agentSession = value;
            }
        }
    }

    private bool CanElevate
    {
        get { lock (_agentLock) { return !IsAgentBusy && _agentTurnCts is null && _pendingApproval is null; } }
    }

    public void ResetChat()
    {
        InvalidateAgentContext();
        Draft.Images.Clear();
        _draft?.Handoff = null;
        if (!Named)
        {
            Title = AppLangResources.Get(AppLangResourceKind.NewConversation);
        }
        Records.Clear();
        ChatMessages.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        InvalidateAgentContext(revokeAccess: true);
        SetTerminal(null);
        _draft?.Dispose();
        ChatMessages.Clear();
    }

    internal void List()
    {
        var selected = Model;
        Listed = true;
        Model = selected;
    }

    internal AiClientLease? TakeApprovalLease()
    {
        lock (_agentLock)
        {
            var lease = _approvalLease;
            _approvalLease = null;
            return lease;
        }
    }

    internal void PublishApproval(PendingApprovalItem pending, AiClientLease lease)
    {
        lock (_agentLock)
        {
            _agentTurnCts!.Token.ThrowIfCancellationRequested();
            if (pending.Authorization != _authorization || _authorization.Mode != AgentAccessMode.Standard)
            {
                throw new OperationCanceledException(_agentTurnCts.Token);
            }
            _pendingApproval = pending;
            _approvalLease = lease;
        }
        NotifyApprovalChanged();
    }

    internal void LogAgentAction(string message) => Terminal?.LogAgentAction(message);

    internal void Unbind()
    {
        SetTerminal(null);
        HostId = null;
        RefreshTarget();
        Records.Changed();
    }

    internal void SetTerminal(SshSessionService? terminal)
    {
        if (ReferenceEquals(Terminal, terminal))
        {
            return;
        }
        var previous = _target;
        lock (_agentLock)
        {
            _target = null;
            InvalidateAgentContext(revokeAccess: true);
        }
        previous?.Dispose();
        if (terminal is not null)
        {
            HostId = terminal.Target.Id;
            _target = new ConversationTarget(this, terminal);
        }
        Revision++;
        _draft?.Handoff = null;
        if (!_disposed && HasChatMessages)
        {
            ChatMessages.Add(AgentChatMessage.CreateNotice(AppLangResources.Get(terminal is null ? AppLangResourceKind.ConversationDisconnected : AppLangResourceKind.ChatTargetChanged)));
        }
        OnPropertyChanged(nameof(Terminal));
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(CanUseTools));
        RefreshTarget();
    }

    internal void SetModel(AiModelRef? model, bool identityChanged)
    {
        if (identityChanged)
        {
            InvalidateAgentContext(revokeAccess: true);
            Revision++;
            _draft?.Handoff = null;
            Reasoning = null;
        }
        Model = model;
        ValidateReasoning();
        if (identityChanged && HasChatMessages)
        {
            ChatMessages.Add(AgentChatMessage.CreateNotice(AppLangResources.Format(AppLangResourceKind.NewModelContext, ModelLabel)));
        }
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(CanUseTools));
        OnPropertyChanged(nameof(CanGrantFullAccess));
    }

    internal void ChangeReasoning(string? effort)
    {
        if (CanChangeModel && (effort is null || Settings?.Capabilities.ReasoningEfforts.Contains(effort) == true))
        {
            Manager.Include(this);
            Reasoning = effort;
            Records.Changed();
        }
    }

    internal void RefreshTarget()
    {
        OnPropertyChanged(nameof(HostName));
        OnPropertyChanged(nameof(EndpointSummary));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(CanGrantFullAccess));
        OnPropertyChanged(nameof(PendingApprovalRisk));
    }

    internal bool TrySetAgentAccess(AgentAccessMode mode) => (mode is AgentAccessMode.ReadOnly or AgentAccessMode.Standard) && ChangeAccess(mode, null);

    internal bool TryGrantFullAccess(FullAccessRequest request) => ChangeAccess(AgentAccessMode.Full, request);

    // 本地气泡在换代后仍可回看；只有当前模型会话已接收的图片才会在追问中重传。
    internal void RecordImageHistory(AgentSession session)
    {
        lock (_agentLock)
        {
            _hasImageHistory |= ReferenceEquals(_agentSession, session);
        }
    }

    internal void RegisterAgentTurn(CancellationTokenSource turn)
    {
        lock (_agentLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_agentTurnCts is not null)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisBusy));
            }
            _agentTurnCts = turn;
        }
    }

    internal void UnregisterAgentTurn(CancellationTokenSource turn, bool? completed = null)
    {
        lock (_agentLock)
        {
            if (ReferenceEquals(_agentTurnCts, turn))
            {
                _agentTurnCts = null;
                // 独立日志分析不使用 SDK 对话上下文，不能结束上一条挂起的工具请求。
                if (completed.HasValue)
                {
                    _incompleteAgentSession = !completed.Value;
                }
            }
        }
    }

    internal bool TryDecideApproval(PendingApprovalItem item, bool approved, CancellationToken ct)
    {
        // 代际在进入审批锁前复核，锁内与断开、清空和服务切换竞争同一张卡片。
        lock (_agentLock)
        {
            if (!ReferenceEquals(item, _pendingApproval) || item.Authorization != _authorization)
            {
                return false;
            }
            if (ct.IsCancellationRequested)
            {
                ClearPendingApproval();
                ct.ThrowIfCancellationRequested();
            }
            _pendingApproval = item.Decide(approved);
        }
        item.Trace.Status = AppLangResources.Get(approved ? AppLangResourceKind.ApprovalAccepted : AppLangResourceKind.ApprovalDeclined);
        NotifyApprovalChanged();
        return true;
    }

    internal void CancelAgentTurn()
    {
        lock (_agentLock)
        {
            _ = _agentTurnCts?.CancelAsync();
            ClearPendingApproval();
        }
    }

    internal void InvalidateAgentContext(bool revokeAccess = false)
    {
        lock (_agentLock)
        {
            _ = _agentTurnCts?.CancelAsync();
            if (revokeAccess)
            {
                RevokeAgentAccess();
            }
            ClearAgentContext();
        }
    }

    // 传输层在 _lifecycleLock 内调用此方法：这里可以取 _agentLock，反向不能在 _agentLock 内访问传输层。
    internal Task EndConnectionAgentContext(ConversationTarget binding)
    {
        lock (_agentLock)
        {
            if (_target != binding)
            {
                return Task.CompletedTask;
            }
            // 立即标记取消，但不在传输锁或关页线程里执行外部取消回调。
            var canceled = _agentTurnCts?.CancelAsync() ?? Task.CompletedTask;
            RevokeAgentAccess();
            ClearAgentContext();
            return canceled;
        }
    }

    internal void RefreshLanguage()
    {
        if (!Named && !HasChatMessages)
        {
            Title = AppLangResources.Get(AppLangResourceKind.NewConversation);
        }
        OnPropertyChanged(nameof(HostName));
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(CanUseTools));
        OnPropertyChanged(nameof(PendingApprovalRisk));
        foreach (var message in ChatMessages.Where(message => message.HasToolCalls))
        {
            message.RefreshToolCallSummary();
        }
    }

    private void ValidateReasoning()
    {
        if (Reasoning is not null && Settings?.Capabilities.ReasoningEfforts.Contains(Reasoning) != true)
        {
            Reasoning = null;
        }
    }

    private void ReleaseApprovalLease()
    {
        if (_approvalLease is { } lease)
        {
            _approvalLease = null;
            Dispatcher.UIThread.Post(lease.Dispose);
        }
    }

    private bool ChangeAccess(AgentAccessMode mode, FullAccessRequest? request)
    {
        AgentAccessMode previous;
        lock (_agentLock)
        {
            if (_disposed || (request is not null && request.Expected != _authorization))
            {
                return false;
            }
            if (mode == _authorization.Mode)
            {
                return true;
            }
            if (mode > _authorization.Mode && !CanElevate)
            {
                return false;
            }

            previous = _authorization.Mode;
            _authorization = new AgentAuthorization(mode, request);
            // 在途工具与未完成的整组审批均随旧授权作废，不能由另一种工具集合续接。
            if (_agentTurnCts is not null || _pendingApproval is not null || _incompleteAgentSession)
            {
                _ = _agentTurnCts?.CancelAsync();
                ClearAgentContext();
            }
        }
        if (previous == AgentAccessMode.Full || mode == AgentAccessMode.Full)
        {
            LogAgentAction(AppLangResources.Get(mode == AgentAccessMode.Full ? AppLangResourceKind.AgentAccessGrantedLog : AppLangResourceKind.AgentAccessRevokedLog));
        }
        NotifyAgentAccessChanged();
        return true;
    }

    private void RevokeAgentAccess()
    {
        var previous = _authorization;
        _authorization = previous.Revoke();
        if (previous.Mode == AgentAccessMode.Full)
        {
            // 断线回调仍持有传输锁，所有界面通知延迟到锁外。
            Dispatcher.UIThread.Post(() =>
            {
                LogAgentAction(AppLangResources.Get(AppLangResourceKind.AgentAccessRevokedLog));
                NotifyAgentAccessChanged();
            });
        }
    }

    private void NotifyAgentAccessChanged()
    {
        OnPropertyChanged(nameof(AgentAccess));
        OnPropertyChanged(nameof(CanGrantFullAccess));
        OnPropertyChanged(nameof(CanSelectStandard));
    }

    private void ClearAgentContext()
    {
        ReleaseApprovalLease();
        _agentSession = null;
        _hasImageHistory = false;
        _incompleteAgentSession = false;
        ClearPendingApproval();
    }

    private void ClearPendingApproval()
    {
        if (_pendingApproval is { } pending)
        {
            _pendingApproval = null;
            ReleaseApprovalLease();
            // 失效立即生效。旧明细和绑定只在 UI 线程更新，不能清掉后来出现的新卡片。
            Dispatcher.UIThread.Post(() =>
            {
                pending.MarkCanceled();
                LogAgentAction(AppLangResources.Format(AppLangResourceKind.ApprovalRevokedLog, pending.ToolName));
                NotifyApprovalChanged();
            });
        }
    }

    private void NotifyApprovalChanged()
    {
        OnPropertyChanged(nameof(CanGrantFullAccess));
        OnPropertyChanged(nameof(CanSelectStandard));
        OnPropertyChanged(nameof(CanChangeModel));
        OnPropertyChanged(nameof(PendingApproval));
        OnPropertyChanged(nameof(HasPendingApproval));
        OnPropertyChanged(nameof(CanStopAgent));
        OnPropertyChanged(nameof(PendingApprovalRisk));
        OnPropertyChanged(nameof(PendingApprovalCommand));
        OnPropertyChanged(nameof(PendingApprovalReason));
        OnPropertyChanged(nameof(IsPendingApprovalHighRisk));
        OnPropertyChanged(nameof(CanInjectPendingApproval));
    }
}
