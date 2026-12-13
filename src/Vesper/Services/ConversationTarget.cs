using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

// 等待连接及任务复测共用同一身份快照。证据不持有连接和权限对象。
internal readonly record struct TargetIdentity(Guid Binding, long? Connection, long Generation)
{
    internal static TargetIdentity Capture(ConversationTarget target) => new(target.Id, target.Terminal.AgentConnectionId, target.Generation);
}

/// <summary>身份来自绑定和传输实例。权限、别名及本轮是否选中只属于当前对话。</summary>
public sealed partial class ConversationTarget : ObservableObject, IDisposable
{
    private AgentAuthorization _authorization = new(AgentAccessMode.Standard);
    private string _alias;
    private long _generation;

    internal ConversationTarget(AgentConversation owner, SshSessionService terminal, string alias = "")
    {
        _alias = alias;
        Owner = owner;
        Terminal = terminal;
        terminal.ConnectionEnding += InvalidateConnectionAsync;
        terminal.PropertyChanged += OnTerminalChanged;
        owner.PropertyChanged += OnOwnerChanged;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public AgentConversation Owner { get; }
    public SshSessionService Terminal { get; }
    public bool IsDedicated => !Terminal.HasTerminal;
    public string DisplayName => Alias.OrDefault(Terminal.HostName);
    public string Summary => $"{DisplayName} · {Terminal.EndpointSummary}";
    public bool CanConnect => !Terminal.IsConnected && !Terminal.IsConnectionPending && !Manual;
    public bool Manual => Terminal.ManualControl;
    public bool IsFull => Authorization.Mode == AgentAccessMode.Full;
    public bool CanGrant => IsSelected && !Manual && !IsFull && Terminal.AgentConnectionId.HasValue && Owner.CanChangeModel && Owner.Settings is { Capabilities.Tools: not false };
    public bool CanSelectStandard => Authorization.Mode != AgentAccessMode.ReadOnly || Owner.CanChangeModel;
    public string AccessLabel
    {
        get
        {
            var key = Authorization.Mode switch
            {
                AgentAccessMode.ReadOnly => ComposerReadOnly,
                AgentAccessMode.Standard => ComposerStandard,
                AgentAccessMode.Full => ComposerFull,
                _ => throw new InvalidOperationException(),
            };
            return AppLangResources.Get(key);
        }
    }

    public string Alias
    {
        get => _alias;
        set
        {
            var alias = value.Trim();
            if (Owner.CanChangeModel && SetProperty(ref _alias, alias))
            {
                NotifyName();
                Owner.RefreshTarget();
                Owner.Records.Changed();
            }
        }
    }

    public bool IsSelected
    {
        get;
        set
        {
            if (Owner.CanChangeModel && SetProperty(ref field, value))
            {
                Owner.Targets.Changed();
                NotifyAccess();
            }
        }
    } = true;

    internal long Generation => Interlocked.Read(ref _generation);
    internal AgentAuthorization Authorization => Volatile.Read(ref _authorization);
    internal bool Released { get; private set; }
    internal string Key => Id.ToString("N");

    public void Dispose()
    {
        Released = true;
        Terminal.ConnectionEnding -= InvalidateConnectionAsync;
        Terminal.PropertyChanged -= OnTerminalChanged;
        Owner.PropertyChanged -= OnOwnerChanged;
        Owner.Manager.Release(this);
    }

    internal void SetAccess(AgentAuthorization access) => Volatile.Write(ref _authorization, access);

    internal void NotifyAccess()
    {
        OnPropertyChanged(nameof(AccessLabel));
        OnPropertyChanged(nameof(IsFull));
        OnPropertyChanged(nameof(CanGrant));
        OnPropertyChanged(nameof(CanSelectStandard));
        OnPropertyChanged(nameof(Manual));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(IsDedicated));
    }

    internal void RevokeAccess()
    {
        var previous = Authorization;
        SetAccess(previous.Revoke());
        if (previous.Mode == AgentAccessMode.Full)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Terminal.LogAgentAction(AppLangResources.Get(AgentAccessRevokedLog));
                NotifyAccess();
                Owner.NotifyAgentAccessChanged();
            });
        }
    }

    // 在传输锁内同步更换身份。证据刷新必须交回 UI 线程，不能反向获取传输锁。
    internal Task InvalidateConnectionAsync(bool preserveHistory)
    {
        Interlocked.Increment(ref _generation);
        var canceled = Owner.Execution.ConnectionEnded(this, preserveHistory);
        Dispatcher.UIThread.Post(() => Owner.Plan.TargetChanged(this));
        return canceled;
    }

    private void NotifyName()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Summary));
    }

    private void OnTerminalChanged(object? sender, PropertyChangedEventArgs e)
    {
        var property = e.PropertyName;
        var connectionChanged = property is nameof(SshSessionService.IsConnected) or nameof(SshSessionService.IsConnectionPending) or nameof(SshSessionService.AgentTrusted);
        if (connectionChanged || property is nameof(SshSessionService.HostName) or nameof(SshSessionService.HasTerminal))
        {
            NotifyName();
            NotifyAccess();
            Owner.RefreshTarget();
        }
    }

    private void OnOwnerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AgentConversation.CanChangeModel) or nameof(AgentConversation.ModelLabel))
        {
            NotifyAccess();
        }
    }
}
