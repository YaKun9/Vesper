using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Settings;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

internal sealed record SavedTarget(string HostId, string Alias);

/// <summary>所有目标变动都在 UI 线程发布。进入工具执行前冻结成独立的不可变数组。</summary>
public sealed partial class ConversationTargets : ObservableObject
{
    private readonly AgentConversation _owner;
    private readonly ObservableCollection<ConversationTarget> _items = [];
    private readonly List<SavedTarget> _unbound;
    private CancellationTokenSource? _connecting;
    private long _revision;

    internal ConversationTargets(AgentConversation owner, SavedTarget[]? saved)
    {
        _owner = owner;
        Items = new ReadOnlyObservableCollection<ConversationTarget>(_items);
        _unbound = saved is null ? [] : [.. saved];
    }

    public ReadOnlyObservableCollection<ConversationTarget> Items { get; }
    public bool ShowInTerminal => Items.Count > 1 || Items.Any(t => t.Manual || t.IsDedicated || !t.IsSelected);
    public ConversationTarget[] TakeoverTargets { get; private set; } = [];
    public bool Multiple => Selected.Length > 1;
    public bool Any => Selected.Length > 0;
    public ConversationTarget? OnlyTarget => Selected is [var only] ? only : null;
    public string Label
    {
        get
        {
            if (OnlyTarget is { } single)
            {
                return single.DisplayName;
            }
            return Any ? AppLangResources.Format(WorkspaceHostCount, Selected.Length) : AppLangResources.Get(WorkspaceHost);
        }
    }

    public string Summary
    {
        get
        {
            if (Selected.Length == 0)
            {
                return AppLangResources.Get(_unbound.Count == 0 ? PureChat : ConversationDisconnected);
            }
            return Selected is [var only] ? only.Summary : string.Join(" · ", Selected.Select(t => t.DisplayName));
        }
    }

    public string Previous
    {
        get
        {
            if (_unbound.Count == 0)
            {
                return string.Empty;
            }
            var names = _unbound.Select(t => t.Alias.OrDefault(AppSettings.Current.Hosts.Find(host => host.Id == t.HostId)?.Name ?? AppLangResources.Get(ConversationDisconnected)));
            return AppLangResources.Format(WorkspacePrevious, string.Join(" · ", names));
        }
    }

    internal ConversationTarget[] Selected { get; private set; } = [];
    internal long Revision => Interlocked.Read(ref _revision);
    internal SavedTarget[] References => [.. _unbound, .. _items.Select(t => new SavedTarget(t.Terminal.Target.Id, t.Alias))];
    internal bool NeedsConnection => Selected.Any(t => t.IsDedicated && !t.Terminal.AgentConnectionId.HasValue);

    internal void Add(SshSessionService session)
    {
        if (!_owner.CanChangeModel || Contains(session))
        {
            return;
        }
        _owner.Manager.Include(_owner);
        var item = new ConversationTarget(_owner, session);
        _items.Add(item);
        _unbound.RemoveAll(t => t.HostId == session.Target.Id);
        Changed();
    }

    // 换绑只发布一次变更。新连接沿用别名和只读限制，完全访问随旧绑定失效。
    internal void SwitchConnection(ConversationTarget target, SshSessionService terminal)
    {
        var replacement = new ConversationTarget(_owner, terminal, target.Alias);
        var access = target.Authorization.Revoke();
        // 既有对话可能已同时绑定这台主机的多个标签。不能为同一终端重复注册工具目标。
        if (_items.FirstOrDefault(item => item.Terminal == terminal) is { } prior)
        {
            if (prior.Authorization.Mode == AgentAccessMode.ReadOnly)
            {
                access = prior.Authorization.Revoke();
            }
            _items.Remove(prior);
            prior.Dispose();
        }
        replacement.SetAccess(access);
        _items[_items.IndexOf(target)] = replacement;
        target.Dispose();
        Changed();
    }

    internal void Remove(ConversationTarget target, bool keepReference = false)
    {
        if (!_items.Remove(target))
        {
            return;
        }
        if (keepReference)
        {
            _unbound.Add(new SavedTarget(target.Terminal.Target.Id, target.Alias));
        }
        target.Dispose();
        if (target.IsSelected)
        {
            Changed();
        }
        else
        {
            // 关闭未选中的终端只更新候选与历史，保留正在使用的目标快照。
            Notify();
            _owner.Records.Changed();
        }
    }

    internal void Replace(SshSessionService? terminal, bool remember)
    {
        if (terminal is not null && _items is [var current] && current.Terminal == terminal && current.IsSelected)
        {
            return;
        }
        if (terminal is null && _items.Count == 0 && remember)
        {
            return;
        }
        _owner.InvalidateAgentContext();
        if (!remember)
        {
            _unbound.Clear();
        }
        foreach (var item in _items)
        {
            if (remember)
            {
                _unbound.Add(new SavedTarget(item.Terminal.Target.Id, item.Alias));
            }
            item.Dispose();
        }
        _items.Clear();
        if (terminal is not null)
        {
            _items.Add(new ConversationTarget(_owner, terminal));
        }
        Changed();
    }

    internal bool Contains(SshSessionService terminal) => _items.Any(t => t.Terminal == terminal);

    internal void Changed()
    {
        Selected = [.. _items.Where(t => t.IsSelected)];
        Interlocked.Increment(ref _revision);
        _owner.TargetsChanged();
    }

    internal void Notify()
    {
        OnPropertyChanged(nameof(ShowInTerminal));
        TakeoverTargets = [.. Selected.Where(t => t.Terminal.IsConnected && !t.Manual)];
        OnPropertyChanged(nameof(TakeoverTargets));
        OnPropertyChanged(nameof(Any));
        OnPropertyChanged(nameof(OnlyTarget));
        OnPropertyChanged(nameof(Multiple));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Previous));
    }

    internal void EndGeneration() => Interlocked.Increment(ref _revision);

    internal async Task<bool> PrepareAsync()
    {
        // 等待指纹时允许用户关闭终端或编辑主机。重连后的引用可能相同，必须核对原代际。
        var selected = Selected;
        var pending = selected.Where(t => t.IsDedicated && !t.Terminal.AgentConnectionId.HasValue).ToArray();
        var active = selected.Except(pending).Select(TargetIdentity.Capture).ToArray();
        await ConnectAsync(pending);
        var connected = Selected == selected && pending.All(t => !t.Released && t.Terminal.AgentConnectionId.HasValue);
        return connected && active.SequenceEqual(selected.Except(pending).Select(TargetIdentity.Capture));
    }

    internal async Task ConnectAsync(IEnumerable<ConversationTarget> targets)
    {
        using var cancellation = new CancellationTokenSource();
        _connecting = cancellation;
        _owner.IsAgentBusy = true;
        try
        {
            using var batch = new SemaphoreSlim(4);
            await Task.WhenAll(targets.Select(async target =>
            {
                if (target.Manual || target.Released)
                {
                    throw new InvalidOperationException(AppLangResources.Get(WorkspaceManual));
                }
                if (!target.Terminal.AgentConnectionId.HasValue)
                {
                    await target.Terminal.ConnectAsync(batch, cancellation.Token);
                }
            }));
            cancellation.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            _connecting = null;
            _owner.IsAgentBusy = false;
        }
    }

    internal void CancelConnect() => _connecting?.Cancel();
}
