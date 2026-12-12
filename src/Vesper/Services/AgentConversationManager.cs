using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;

namespace Vesper.Services;

/// <summary>侧栏只投影选中对话。终端到对话的关联决定显示位置，不参与工具路由。</summary>
public sealed partial class AgentConversationManager : ObservableObject, IDisposable
{
    private readonly SessionManager _sessions;
    private readonly List<AgentConversation> _items = [];
    private readonly Dictionary<SshSessionService, AgentConversation> _recent = [];
    private Task? _opening;
    private long _activation;
    private bool _disposed;
    private Task _closing = Task.CompletedTask;

    internal AgentConversationManager(SessionManager sessions)
    {
        _sessions = sessions;
        Current = For(sessions.ActiveSession);
    }

    internal event Action? CatalogChanged;
    internal event Action? Closing;

    [ObservableProperty]
    public partial AgentConversation Current { get; private set; }

    public bool HasWaiting => _items.Any(item => item != Current && item.HasPendingApproval);
    internal IEnumerable<AgentConversation> Items => _items.Where(item => item.Listed);
    internal ConversationHistoryStore Store { get; } = new();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Closing?.Invoke();
        _closing = Task.WhenAll(_items.Select(item => item.Records.FlushAsync()));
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
        if (terminal is not null && _recent.TryGetValue(terminal, out var recent))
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
        }
    }

    internal void Select(AgentConversation item)
    {
        if (!_items.Contains(item) || item.Archived)
        {
            return;
        }

        if (item.Terminal is { } terminal)
        {
            _recent[terminal] = item;
            if (_sessions.ActiveSession != terminal)
            {
                _sessions.ActivateSession(terminal);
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

    internal bool HasActivity(SshSessionService terminal) => _items.Any(item => item.Terminal == terminal && item.IsAgentBusy);

    internal void Detach(SshSessionService terminal)
    {
        _recent.Remove(terminal);
        foreach (var item in _items.Where(item => item.Terminal == terminal).ToArray())
        {
            if (!item.Listed && item.Draft.IsEmpty && !item.HasChatMessages)
            {
                Remove(item);
                continue;
            }
            Include(item);
            item.SetTerminal(null);
            item.Records.Changed();
        }
    }

    internal void RemoveTarget(HostProfile profile)
    {
        foreach (var terminal in _sessions.Sessions.Where(s => s.HasSameTarget(profile)))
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
        if (!item.CanChangeModel || (terminal is not null && !_sessions.Sessions.Contains(terminal)))
        {
            return;
        }
        if (ReferenceEquals(item.Terminal, terminal) && (terminal is not null || item.HostId is null))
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
            Follow(terminal);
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
        if (terminal is null)
        {
            item.InvalidateAgentContext(revokeAccess: true);
        }
        else
        {
            item.SetTerminal(null);
        }
        item.Records.Changed();
        Follow(terminal);
    }

    internal void Archive(AgentConversation item, bool archived)
    {
        if (!item.CanChangeModel)
        {
            return;
        }
        item.Archived = archived;
        if (archived)
        {
            var terminal = item.Terminal;
            Forget(item);
            item.SetTerminal(null);
            if (ReferenceEquals(Current, item))
            {
                Follow(terminal);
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

    internal FullAccessRequest? CaptureFullAccess()
    {
        var item = Current;
        if (!item.CanGrantFullAccess || item.InputConnectionId is not { } id || item.Settings is not { } settings)
        {
            return null;
        }
        Include(item);
        return new FullAccessRequest(item, _activation, id, settings);
    }

    internal bool TryGrantFullAccess(FullAccessRequest request) =>
        request.IsCurrent(Current, _activation) && request.Conversation.TryGrantFullAccess(request);

    private static bool Affected(AiCatalog previous, AiCatalog current, AiModelRef? model)
    {
        var before = previous.Resolve(model);
        var after = current.Resolve(model);
        // Responses 设置窗口后由本地管理历史，不能续接旧的服务端响应 ID。
        return (before?.Protocol == AiProtocol.Responses && before.Capabilities.ContextWindow.HasValue != after?.Capabilities.ContextWindow.HasValue) ||
            before?.Revision != after?.Revision || before?.Capabilities.Tools != after?.Capabilities.Tools ||
            before?.Capabilities.Images != after?.Capabilities.Images || before?.Capabilities.Streaming != after?.Capabilities.Streaming;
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
        Current = item;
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
    }
}
