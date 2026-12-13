using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public sealed record ConversationRow(AgentConversation Chat, string? Heading);

/// <summary>两种模式只改变内容呈现。用户明确指定的终端或主机决定工具目标。</summary>
public sealed partial class AiWorkspace : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly AppSettings _settings = AppSettings.Current;
    private int _selection;

    internal AiWorkspace(MainViewModel main)
    {
        _main = main;
        _main.Conversations.LibraryChanged += Refresh;
        _main.Conversations.PropertyChanged += OnConversationChanged;
        ListVisible = !_settings.AiConversationListHidden;
        Active = _settings.AiWorkspaceActive;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingList))]
    public partial bool Active { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingList))]
    public partial bool ListVisible { get; private set; }

    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ConversationRow[] Conversations { get; private set; } = [];

    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    public bool ShowingList => Active && ListVisible;
    public string ModeTitle => AppLangResources.Get(Active ? AppLangResourceKind.WorkspaceTerminal : AppLangResourceKind.WorkspaceMode);
    public AgentConversation Current => _main.Conversations.Current;

    internal void ResetLayout()
    {
        ListVisible = true;
        _settings.AiConversationListHidden = false;
        _settings.TrySavePreferences();
    }

    internal WorkspaceHost[] GetHosts()
    {
        var bindings = Current.Targets.Items.ToLookup(item => item.Terminal.Target);
        var saved = _settings.Hosts.ToDictionary(host => host.Target);
        var terminals = _main.SessionManager.Sessions.ToLookup(session => session.Target);
        var keys = bindings.Select(group => group.Key).Concat(saved.Keys).Concat(terminals.Select(group => group.Key));
        return [.. keys.Distinct().Select(key => new WorkspaceHost(key, saved.GetValueOrDefault(key), bindings[key].FirstOrDefault(item => item.IsSelected) ?? bindings[key].FirstOrDefault(), [.. terminals[key]]))];
    }

    internal void Refresh()
    {
        if (!Active)
        {
            return;
        }

        var today = DateTime.Today;
        var chats = _main.Conversations.Items
            .Where(c => !c.Archived && (Filter.IsBlank() || c.Title.ContainsIgnoreCase(Filter) || c.Targets.Summary.ContainsIgnoreCase(Filter)))
            .OrderByDescending(c => c.Pinned)
            .ThenByDescending(c => c.Records.Updated);
        var rows = new List<ConversationRow>();
        AppLangResourceKind? previous = null;
        foreach (var chat in chats)
        {
            var group = chat.Pinned ? AppLangResourceKind.WorkspacePinned : DateGroup(chat.Records.Updated.LocalDateTime.Date, today);
            rows.Add(new ConversationRow(chat, group == previous ? null : AppLangResources.Get(group)));
            previous = group;
        }
        Conversations = [.. rows];
    }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(ModeTitle));
        Refresh();
        Current.Plan.RefreshState();
        foreach (var target in Current.Targets.Items)
        {
            target.NotifyAccess();
        }
    }

    internal void ChooseConnection(WorkspaceHost host, SshSessionService? terminal)
    {
        var binding = host.Binding;
        if (!Current.CanChangeModel || binding is { Released: true } or { Manual: true })
        {
            return;
        }
        // 菜单打开后可能已切换对话或添加同一主机，禁止用旧菜单覆盖新的绑定。
        if (binding is null ? Current.Targets.Items.Any(item => item.Terminal.Target == host.Target) : binding.Owner != Current)
        {
            return;
        }
        if (terminal is null)
        {
            if (binding is { IsDedicated: true })
            {
                binding.IsSelected = true;
                return;
            }
            if (host.Profile is not { } profile || profile.Target != host.Target || !_settings.Hosts.Contains(profile))
            {
                return;
            }
            terminal = _main.SessionManager.CreateAiSession(profile);
        }
        else if (terminal.Target != host.Target || !_main.SessionManager.Sessions.Contains(terminal))
        {
            return;
        }
        if (binding is null)
        {
            Current.Targets.Add(terminal);
        }
        else if (binding.Terminal == terminal)
        {
            binding.IsSelected = true;
        }
        else
        {
            Current.Targets.SwitchConnection(binding, terminal);
        }
        Refresh();
    }

    internal async Task TakeOverAsync(ConversationTarget target)
    {
        var terminal = target.Terminal;
        Error = string.Empty;
        if (target.Released || target.Owner != Current || !terminal.IsConnected)
        {
            Error = AppLangResources.Get(AppLangResourceKind.WorkspaceNotReady);
            return;
        }

        _main.Conversations.SetManual(terminal, true);
        try
        {
            await _main.SessionManager.TakeOverAsync(terminal);
            if (Active && Current == target.Owner)
            {
                Toggle();
            }
            _main.SessionManager.ActivateSession(terminal);
        }
        catch (Exception error)
        {
            Error = SensitiveDataRedactor.Redact(error.Message);
        }
    }

    internal async Task ConnectAsync(ConversationTarget target)
    {
        if (!Current.CanChangeModel || !target.CanConnect || target.Owner != Current)
        {
            return;
        }
        Error = string.Empty;
        try
        {
            await Current.Targets.ConnectAsync([target]);
        }
        catch (OperationCanceledException)
        {
            Error = AppLangResources.Get(AppLangResourceKind.TurnCanceled);
        }
        catch (Exception error)
        {
            Error = SensitiveDataRedactor.Redact(error.Message);
        }
    }

    internal void Resume(AgentConversation conversation)
    {
        if (conversation.Plan.Resume())
        {
            Error = string.Empty;
            _main.Composer.ShowError(null);
            _main.RefreshAgentCommands();
        }
        else
        {
            var manual = conversation.Targets.Selected.Any(t => t.Manual);
            _main.Composer.ShowError(manual ? AppLangResourceKind.WorkspaceReleaseFirst : AppLangResourceKind.WorkspaceNotReady);
        }
    }

    private static AppLangResourceKind DateGroup(DateTime date, DateTime today)
    {
        if (date >= today)
        {
            return AppLangResourceKind.WorkspaceToday;
        }
        return date == today.AddDays(-1) ? AppLangResourceKind.WorkspaceYesterday : AppLangResourceKind.WorkspaceEarlier;
    }

    partial void OnFilterChanged(string value) => Refresh();

    partial void OnActiveChanged(bool value)
    {
        _main.SessionManager.InWorkspace = value;
        OnPropertyChanged(nameof(ModeTitle));
        if (value)
        {
            Refresh();
            LoadIndex();
        }
    }

    private void OnConversationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentConversationManager.Current))
        {
            _selection++;
            Error = string.Empty;
            OnPropertyChanged(nameof(Current));
        }
    }

    private async void LoadIndex()
    {
        try
        {
            await _main.Conversations.OpenAsync();
            Refresh();
        }
        catch (Exception ex)
        {
            Error = SensitiveDataRedactor.Redact(ex.Message);
        }
    }

    [RelayCommand]
    private void Toggle()
    {
        Active = !Active;
        _settings.AiWorkspaceActive = Active;
        _settings.TrySavePreferences();
    }

    [RelayCommand]
    private void ToggleList()
    {
        ListVisible = !ListVisible;
        _settings.AiConversationListHidden = !ListVisible;
        _settings.TrySavePreferences();
    }

    [RelayCommand]
    private void New()
    {
        Filter = string.Empty;
        _main.Conversations.New(null);
    }

    [RelayCommand]
    private async Task SelectAsync(AgentConversation item)
    {
        // 加载期间用户可能已切到另一条对话，旧请求完成时不能抢回焦点。
        var revision = ++_selection;
        try
        {
            if (!item.HasChatMessages)
            {
                await item.Records.LoadEarlierAsync();
            }
            if (_selection == revision)
            {
                _main.Conversations.Select(item);
            }
        }
        catch (Exception error)
        {
            Error = SensitiveDataRedactor.Redact(error.Message);
        }
    }

    [RelayCommand]
    private void End()
    {
        var item = Current;
        item.CancelAgentTurn();
        item.InvalidateAgentContext(revokeAccess: true);
        foreach (var target in item.Targets.Items.Where(t => t.IsDedicated).ToArray())
        {
            item.Targets.Remove(target, keepReference: true);
        }
        item.Plan.End();
        item.Records.Changed();
    }
}
