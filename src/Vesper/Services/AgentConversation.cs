using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Agents.AI;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;
using Vesper.Skills;
using Vesper.ViewModels;

namespace Vesper.Services;

/// <summary>一个对话独占草稿、模型上下文和审批。终端只在显式绑定期间提供执行通道。</summary>
public sealed partial class AgentConversation : ObservableObject, IDisposable
{
    private AgentDraft? _draft;

    internal AgentConversation(AgentConversationManager manager, SshSessionService? terminal, ConversationHistory? history = null)
    {
        Manager = manager;
        Execution = new AgentExecution(this);
        Id = history?.Id ?? Guid.NewGuid();
        var saved = history?.Snapshot;
        Listed = history is not null;
        Named = saved?.Named == true;
        Title = saved?.Title ?? AppLangResources.Get(AppLangResourceKind.NewConversation);
        Model = saved switch
        {
            null => AppSettings.Current.Ai.DefaultModel,
            { ServiceId: { } service, ModelId: { } model } => new AiModelRef(service, model),
            _ => null,
        };
        Reasoning = saved?.Reasoning;
        ValidateReasoning();
        Archived = saved?.Archived == true;
        Pinned = saved?.Pinned == true;
        Records = new ConversationRecords(this, history);
        Targets = new ConversationTargets(this, saved?.Targets);
        Plan = new AgentWorkPlan(this);
        Skills = new AgentSkillSelection(this, saved?.Skills);
        Mcp = new McpSelection(this, saved?.McpTools);
        Mcp.Changed += OnMcpChanged;
        SetTerminal(terminal);
        ChatMessages.CollectionChanged += (_, change) =>
        {
            // 新消息会改变上下文。仅最末尾尚未交付的请求可在原处重试。
            if (change.NewStartingIndex > 0 && change.NewStartingIndex == ChatMessages.Count - 1)
            {
                ChatMessages[change.NewStartingIndex - 1].Pending?.Retire();
            }
            OnPropertyChanged(nameof(HasChatMessages));
        };
    }

    public Guid Id { get; }
    [ObservableProperty]
    public partial bool IsCurrent { get; internal set; }
    public ConversationTargets Targets { get; }
    public AgentWorkPlan Plan { get; }
    public AgentSkillSelection Skills { get; }
    public string HostName => Targets.OnlyTarget?.DisplayName ?? Targets.Summary;
    public string EndpointSummary => Terminal?.EndpointSummary ?? string.Empty;
    public SshSessionService? Terminal => Targets.OnlyTarget?.Terminal;
    public bool HasTarget => Targets.Any;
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
            var duplicate = AppSettings.Current.Ai.Services.Exists(service => service.Enabled && service.ServiceId != selected.ServiceId && service.Models.Exists(model => model.Enabled && model.DisplayName.EqualsIgnoreCase(selected.DisplayName)));
            return duplicate ? $"{selected.ServiceName} · {selected.DisplayName}" : selected.DisplayName;
        }
    }
    public bool CanChangeModel => !Disposed && !IsAgentBusy && Execution.Idle;
    public ObservableCollection<AgentChatMessage> ChatMessages { get; } = [];

    public bool HasChatMessages => ChatMessages.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStopAgent))]
    [NotifyPropertyChangedFor(nameof(CanChangeModel))]
    [NotifyPropertyChangedFor(nameof(CanGrantFullAccess))]
    [NotifyPropertyChangedFor(nameof(CanSelectStandard))]
    public partial bool IsAgentBusy { get; set; }

    public bool CanStopAgent => IsAgentBusy || HasPendingApproval;

    public AgentAccessMode AgentAccess => Targets.OnlyTarget?.Authorization.Mode ?? AgentAccessMode.Standard;
    public bool CanGrantFullAccess => Targets.OnlyTarget?.CanGrant == true;
    public bool CanSelectStandard => AgentAccess != AgentAccessMode.ReadOnly || CanChangeModel;

    public PendingApprovalItem? PendingApproval => Execution.Pending;
    public bool HasPendingApproval => PendingApproval is not null;

    public string PendingApprovalRisk
    {
        get
        {
            if (PendingApproval is not { } approval)
            {
                return string.Empty;
            }

            var risk = approval.RiskSummary;
            return approval.Count == 1 ? risk : AppLangResources.Format(AppLangResourceKind.ApprovalProgress, risk, approval.Number, approval.Count);
        }
    }

    public string PendingApprovalCommand => PendingApproval?.CommandPreview ?? string.Empty;

    public string PendingApprovalReason => PendingApproval?.Reason ?? string.Empty;
    public bool IsPendingApprovalHighRisk => PendingApproval?.RiskLevel == AppLangResourceKind.HighRisk;
    public bool CanInjectPendingApproval => PendingApproval is { CanInject: true };
    internal McpSelection Mcp { get; }
    internal string? HostId => Targets.OnlyTarget?.Terminal.Target.Id;
    internal AgentConversationManager Manager { get; }
    internal AgentDraft Draft => _draft ??= new AgentDraft();
    internal bool HasImageHistory => Execution.HasImageHistory;
    internal bool Disposed { get; private set; }
    internal AgentExecution Execution { get; }
    internal long? InputConnectionId => Terminal?.AgentConnectionId;
    internal bool Named { get; set; }
    internal Guid BindingId => Targets.OnlyTarget?.Id ?? Guid.Empty;
    internal long Revision => Targets.Revision;
    internal AgentDestination Destination => new(Id, BindingId, Revision, InputConnectionId, Model, Settings?.Revision);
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

    internal AgentAuthorization Authorization => Execution.Authorization;
    internal AgentSession? AgentSession => Execution.Session;

    public void ResetChat()
    {
        InvalidateAgentContext();
        Plan.Reset();
        Skills.Reset();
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
        if (Disposed)
        {
            return;
        }
        Disposed = true;
        Mcp.Changed -= OnMcpChanged;
        Mcp.Dispose();
        Skills.Dispose();
        Targets.CancelConnect();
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

    internal void LogAgentAction(string message) => Terminal?.LogAgentAction(message);

    internal void Unbind() => Targets.Replace(null, remember: false);

    internal void SetTerminal(SshSessionService? terminal) => Targets.Replace(terminal, remember: terminal is null);

    internal void TargetsChanged()
    {
        InvalidateAgentContext();
        _draft?.Handoff = null;
        if (!Disposed && HasChatMessages)
        {
            ChatMessages.Add(AgentChatMessage.CreateNotice(AppLangResources.Get(HasTarget ? AppLangResourceKind.ChatTargetChanged : AppLangResourceKind.ConversationDisconnected)));
        }
        OnPropertyChanged(nameof(Terminal));
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(CanUseTools));
        NotifyAgentAccessChanged();
        Plan.TargetsChanged();
        RefreshTarget();
        if (!Disposed && Listed)
        {
            Records.Changed();
        }
    }

    internal void SetModel(AiModelRef? model, bool identityChanged)
    {
        if (identityChanged)
        {
            InvalidateAgentContext(revokeAccess: true);
            Targets.EndGeneration();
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
        Targets.Notify();
        OnPropertyChanged(nameof(HostName));
        OnPropertyChanged(nameof(EndpointSummary));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(CanGrantFullAccess));
        OnPropertyChanged(nameof(PendingApprovalRisk));
    }

    internal bool TrySetAgentAccess(AgentAccessMode mode) => Targets.OnlyTarget is { } binding && TrySetAgentAccess(binding, mode);

    internal bool TrySetAgentAccess(ConversationTarget binding, AgentAccessMode mode)
    {
        return mode is AgentAccessMode.ReadOnly or AgentAccessMode.Standard && Execution.ChangeAccess(binding, mode, null);
    }

    internal bool TryGrantFullAccess(FullAccessRequest request) => Execution.ChangeAccess(request.Binding, AgentAccessMode.Full, request);

    internal void CancelAgentTurn()
    {
        Targets.CancelConnect();
        Plan.Stop();
        Execution.Stop();
    }

    internal void InvalidateAgentContext(bool revokeAccess = false) => Execution.Invalidate(revokeAccess);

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

    internal void NotifyAgentAccessChanged()
    {
        OnPropertyChanged(nameof(AgentAccess));
        OnPropertyChanged(nameof(CanGrantFullAccess));
        OnPropertyChanged(nameof(CanSelectStandard));
    }

    internal void NotifyApprovalChanged()
    {
        Plan.RefreshState();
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

    partial void OnIsAgentBusyChanged(bool value) => Plan.RefreshState();

    private void ValidateReasoning()
    {
        if (Reasoning is not null && Settings?.Capabilities.ReasoningEfforts.Contains(Reasoning) != true)
        {
            Reasoning = null;
        }
    }

    private void OnMcpChanged(bool revoked)
    {
        Manager.Include(this);
        if (revoked)
        {
            InvalidateAgentContext();
        }
        Records.Changed();
        OnPropertyChanged(nameof(Mcp));
    }
}
