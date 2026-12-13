using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;
using Vesper.Skills;

namespace Vesper.Services;

/// <summary>侧栏只投影选中对话。终端到对话的关联决定显示位置，不参与工具路由。</summary>
public sealed partial class AgentConversationManager : ObservableObject, IDisposable
{
    private readonly List<AgentConversation> _items = [];
    private readonly Dictionary<SshSessionService, AgentConversation> _recent = [];
    private Task? _opening;
    private long _activation;
    private bool _disposed;
    private Task _closing = Task.CompletedTask;

    internal AgentConversationManager(SessionManager sessions)
    {
        Sessions = sessions;
        Current = For(sessions.ActiveSession);
        Current.IsCurrent = true;
    }

    internal event Action? CatalogChanged;
    internal event Action? Closing;
    internal event Action? LibraryChanged;

    [ObservableProperty]
    public partial AgentConversation Current { get; private set; }

    public bool HasWaiting => _items.Any(item => item != Current && item.HasPendingApproval);
    internal IEnumerable<AgentConversation> Items => _items.Where(item => item.Listed);
    internal SkillCatalog Skills { get; } = new();
    internal McpRegistry Mcp { get; } = new();
    internal SessionManager Sessions { get; }
    internal ConversationHistoryStore Store { get; } = new();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Closing?.Invoke();
        _closing = Task.WhenAll(_items.Select(item => item.Records.FlushAsync()).Append(Mcp.CloseAsync()));
        foreach (var item in _items)
        {
            item.PropertyChanged -= Observe;
            item.Dispose();
        }
        _items.Clear();
        _recent.Clear();
    }

    internal Task FlushAsync() => _closing;

    internal Task OpenAsync()
    {
        if (_opening is null or { IsFaulted: true })
        {
            _opening = ReadIndexAsync();
        }
        return _opening;
    }

    internal AgentConversation For(SshSessionService? terminal)
    {
        if (terminal is not null && _recent.TryGetValue(terminal, out var recent) && recent.Terminal == terminal)
        {
            return recent;
        }
        var item = _items.LastOrDefault(c => c.Terminal == terminal && !c.Archived && (terminal is not null || (!c.Listed && c.HostId is null))) ?? Create(terminal);
        if (terminal is not null)
        {
            _recent[terminal] = item;
        }
        return item;
    }

    internal AgentConversation New(SshSessionService? terminal)
    {
        var previous = Current;
        var item = Create(terminal);
        Include(item);
        Select(item);
        if (!previous.Listed && previous.Terminal == terminal && previous.Draft.IsEmpty && !previous.HasChatMessages)
        {
            Remove(previous);
        }
        return item;
    }

    internal void Include(AgentConversation item)
    {
        if (!item.Listed)
        {
            item.List();
            item.Records.Start();
            LibraryChanged?.Invoke();
        }
    }

    internal void Select(AgentConversation item)
    {
        if (!_items.Contains(item) || item.Archived)
        {
            return;
        }

        if (item.Terminal is { HasTerminal: true } terminal)
        {
            _recent[terminal] = item;
            if (!Sessions.InWorkspace && Sessions.ActiveSession != terminal)
            {
                Sessions.ActivateSession(terminal);
            }
        }
        Display(item);
    }

    internal void Follow(SshSessionService? terminal)
    {
        if (!_disposed)
        {
            Display(For(terminal));
        }
    }

    internal bool HasActivity(SshSessionService terminal) => _items.Any(item => item.Targets.Contains(terminal) && item.IsAgentBusy);

    internal void Detach(SshSessionService terminal)
    {
        _recent.Remove(terminal);
        foreach (var item in _items.Where(item => item.Targets.Contains(terminal)).ToArray())
        {
            if (!item.Listed && item.Draft.IsEmpty && !item.HasChatMessages)
            {
                Remove(item);
                continue;
            }
            Include(item);
            item.Targets.Remove(item.Targets.Items.Single(t => t.Terminal == terminal), keepReference: true);
        }
    }

    internal void RemoveTarget(HostProfile profile)
    {
        foreach (var terminal in Sessions.AllSessions.Where(s => s.HasSameTarget(profile)).ToArray())
        {
            Detach(terminal);
        }
        if (!_items.Contains(Current))
        {
            Follow(null);
        }
        OnPropertyChanged(nameof(HasWaiting));
    }

    internal void Bind(AgentConversation item, SshSessionService? terminal)
    {
        if (!item.CanChangeModel || (terminal is not null && !Sessions.Sessions.Contains(terminal)))
        {
            return;
        }
        if (item.Targets.Items.Count <= 1 && ReferenceEquals(item.Terminal, terminal) && (terminal is not null || item.Targets.References.Length == 0))
        {
            return;
        }
        Include(item);
        Forget(item);
        if (terminal is null)
        {
            item.Unbind();
        }
        else
        {
            item.SetTerminal(terminal);
            item.Records.Changed();
        }
        if (item == Current)
        {
            Select(item);
        }
    }

    internal async Task DeleteAsync(AgentConversation item)
    {
        item.InvalidateAgentContext(revokeAccess: true);
        await item.Records.DeleteAsync();
        var terminal = item.Terminal;
        Remove(item);
        if (ReferenceEquals(Current, item))
        {
            Follow(terminal is { HasTerminal: true } ? terminal : null);
        }
        OnPropertyChanged(nameof(HasWaiting));
    }

    internal void Close(AgentConversation item)
    {
        if (item != Current || !item.CanChangeModel)
        {
            return;
        }
        var terminal = item.Terminal;
        Forget(item);
        item.InvalidateAgentContext(revokeAccess: true);
        item.SetTerminal(null);
        item.Records.Changed();
        Follow(terminal is { HasTerminal: true } && Sessions.Sessions.Contains(terminal) ? terminal : null);
    }

    internal void Archive(AgentConversation item, bool archived)
    {
        if (!item.CanChangeModel)
        {
            return;
        }
        item.Archived = archived;
        LibraryChanged?.Invoke();
        if (archived)
        {
            var terminal = item.Terminal;
            Forget(item);
            item.SetTerminal(null);
            if (ReferenceEquals(Current, item))
            {
                Follow(terminal is { HasTerminal: true } ? terminal : null);
            }
        }
        item.Records.Changed();
    }

    internal async Task DeleteSavedHistoryAsync()
    {
        await OpenAsync();
        foreach (var item in Items.Where(c => c.Records.Enabled).ToArray())
        {
            if (!item.CanChangeModel)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.LogAnalysisBusy));
            }
        }
        foreach (var item in Items.Where(c => c.Records.Enabled).ToArray())
        {
            await item.Records.DeleteAsync();
        }
    }

    internal bool SelectModel(AgentConversation item, AiModelRef model)
    {
        if (item != Current || !item.CanChangeModel || AppSettings.Current.Ai.Resolve(model) is null)
        {
            return false;
        }
        Include(item);
        item.SetModel(model, model != item.Model);
        item.Records.Changed();
        return true;
    }

    internal int CountAffected(AiCatalog next) => Items.Count(item => !item.CanChangeModel && Affected(AppSettings.Current.Ai, next, item.Model));

    internal bool HasBusyRemoval(AiCatalog next) => Items.Any(item => !item.CanChangeModel && item.Settings is not null && next.Resolve(item.Model) is null);

    internal void ApplyCatalog(AiCatalog previous)
    {
        var current = AppSettings.Current.Ai;
        foreach (var item in _items.ToArray())
        {
            var changed = Affected(previous, current, item.Model);
            item.SetModel(item.Model, changed);
            if (changed && item.Listed)
            {
                item.Records.Changed();
            }
        }
        CatalogChanged?.Invoke();
    }

    internal FullAccessRequest? CaptureFullAccess() => Current.Targets.OnlyTarget is { } target ? CaptureFullAccess(target) : null;

    internal FullAccessRequest? CaptureFullAccess(ConversationTarget target)
    {
        var item = Current;
        if (target.Owner != item || !target.CanGrant || target.Terminal.AgentConnectionId is not { } id || item.Settings is not { } settings)
        {
            return null;
        }
        Include(item);
        return new FullAccessRequest(item, target, _activation, id, settings);
    }

    internal bool TryGrantFullAccess(FullAccessRequest request)
    {
        return request.IsCurrent(Current, _activation) && request.Conversation.TryGrantFullAccess(request);
    }

    internal void Release(ConversationTarget target)
    {
        var terminal = target.Terminal;
        if (_recent.GetValueOrDefault(terminal) == target.Owner)
        {
            _recent.Remove(terminal);
        }
        if (!terminal.HasTerminal)
        {
            Sessions.ReleaseAiSession(terminal);
        }
    }

    internal void SetManual(SshSessionService terminal, bool manual)
    {
        terminal.ManualControl = manual;
        foreach (var item in _items.Where(item => item.Targets.Contains(terminal)))
        {
            var binding = item.Targets.Items.Single(t => t.Terminal == terminal);
            if (manual)
            {
                if (binding.IsSelected)
                {
                    item.Plan.Pause();
                }
                _ = binding.InvalidateConnectionAsync(preserveHistory: false);
            }
            binding.NotifyAccess();
            item.RefreshTarget();
        }
    }

    private static bool Affected(AiCatalog previous, AiCatalog current, AiModelRef? model)
    {
        var before = previous.Resolve(model);
        var after = current.Resolve(model);
        // Responses 设置窗口后由本地管理历史，不能续接旧的服务端响应 ID。
        var historyChanged = before?.Protocol == AiProtocol.Responses && before.Capabilities.ContextWindow.HasValue != after?.Capabilities.ContextWindow.HasValue;
        return historyChanged || before?.Revision != after?.Revision || before?.Capabilities.Tools != after?.Capabilities.Tools || before?.Capabilities.Images != after?.Capabilities.Images;
    }

    private async Task ReadIndexAsync()
    {
        var histories = await Store.OpenAsync();
        if (_disposed)
        {
            return;
        }
        foreach (var history in histories)
        {
            if (!_items.Exists(item => item.Id == history.Id))
            {
                Create(null, history);
            }
        }
    }

    private void Display(AgentConversation item)
    {
        if (Current == item)
        {
            return;
        }
        _activation++;
        Current.IsCurrent = false;
        Current = item;
        item.IsCurrent = true;
        LibraryChanged?.Invoke();
        OnPropertyChanged(nameof(HasWaiting));
    }

    private AgentConversation Create(SshSessionService? terminal, ConversationHistory? history = null)
    {
        var item = new AgentConversation(this, terminal, history);
        item.PropertyChanged += Observe;
        _items.Add(item);
        return item;
    }

    private void Observe(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AgentConversation.Title) or nameof(AgentConversation.HasPendingApproval) or nameof(AgentConversation.IsAgentBusy))
        {
            LibraryChanged?.Invoke();
        }
        if (e.PropertyName == nameof(AgentConversation.HasPendingApproval))
        {
            OnPropertyChanged(nameof(HasWaiting));
        }
    }

    private void Forget(AgentConversation item)
    {
        if (item.Terminal is { } terminal && _recent.GetValueOrDefault(terminal) == item)
        {
            _recent.Remove(terminal);
        }
    }

    private void Remove(AgentConversation item)
    {
        Forget(item);
        item.PropertyChanged -= Observe;
        _items.Remove(item);
        item.Dispose();
        LibraryChanged?.Invoke();
    }
}
