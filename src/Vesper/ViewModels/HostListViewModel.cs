using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.ViewModels;

// null 表示全部，空字符串表示未分组。筛选永远不依赖本地化显示名。
public sealed record HostGroupFilter(string? Name, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class HostListRow(HostProfile profile, bool batchMode, Action changed) : ObservableObject
{
    public HostProfile Profile { get; } = profile;

    public bool IsBatchMode { get; } = batchMode;

    public string Details => Profile.Group.IsEmpty() ? Profile.Tag : $"{Profile.Tag} · {Profile.Group}";

    [ObservableProperty]
    public partial bool IsActive { get; internal set; }

    [ObservableProperty]
    public partial bool IsConnected { get; internal set; }

    [ObservableProperty]
    public partial bool IsConnectionPending { get; internal set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>多选仅在当前可见列表有效。搜索、切组、退出批量模式和保存都会清除旧选择。</summary>
public sealed partial class HostListViewModel : ObservableObject
{
    private readonly SessionManager _sessions;
    private readonly Func<List<HostProfile>, bool> _persist;
    private IReadOnlyList<HostProfile> _hosts = [];
    private bool _selectingAll;

    internal HostListViewModel(SessionManager sessions, IReadOnlyList<HostProfile> hosts, Func<List<HostProfile>, bool> persist)
    {
        _sessions = sessions;
        _persist = persist;
        _sessions.SessionStatesChanged += RefreshConnectionStates;
        Reload(hosts);
    }

    [ObservableProperty]
    public partial string Search { get; set; } = string.Empty;

    [ObservableProperty]
    public partial HostGroupFilter? SelectedGroup { get; set; }

    [ObservableProperty]
    public partial bool IsBatchMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDestination))]
    public partial string Destination { get; set; } = string.Empty;

    [ObservableProperty]
    public partial IReadOnlyList<HostGroupFilter> Groups { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial IReadOnlyList<HostListRow> Rows { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(SelectionLabel))]
    public partial int SelectionCount { get; private set; }

    public bool HasDestination => Destination.HasValue();

    public bool IsEmpty => Rows.Count == 0;

    public bool HasSelection => SelectionCount > 0;

    public string SelectionLabel => AppLangResources.Format(AppLangResourceKind.HostsSelectionCount, SelectionCount);

    public string BatchLabel => AppLangResources.Get(IsBatchMode ? AppLangResourceKind.HostsBatchDone : AppLangResourceKind.HostsBatch);

    public string SelectLabel => AppLangResources.Get(HasSelection && SelectionCount == Rows.Count ? AppLangResourceKind.HostsClearSelection : AppLangResourceKind.HostsSelectVisible);

    internal void Reload(IReadOnlyList<HostProfile> hosts)
    {
        _hosts = hosts;
        var previous = SelectedGroup?.Name;
        var names = hosts.Select(h => h.Group).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        Groups =
        [
            new(null, AppLangResources.Get(AppLangResourceKind.HostsAllGroups)),
            new(string.Empty, AppLangResources.Get(AppLangResourceKind.HostsUngrouped)),
            .. names.Select(g => new HostGroupFilter(g, g)),
        ];
        SelectedGroup = Groups.FirstOrDefault(g => g.Name.EqualsIgnoreCase(previous)) ?? Groups[0];
        Filter();
    }

    internal void RefreshLanguage()
    {
        Reload(_hosts);
        OnPropertyChanged(nameof(BatchLabel));
        OnPropertyChanged(nameof(SelectionLabel));
    }

    internal void RefreshActiveHost()
    {
        var active = _sessions.ActiveSession;
        foreach (var row in Rows)
        {
            row.IsActive = !IsBatchMode && active?.HasSameTarget(row.Profile) == true;
        }
    }

    internal void RefreshConnectionStates()
    {
        foreach (var row in Rows)
        {
            var connected = false;
            var pending = false;
            foreach (var session in _sessions.Sessions)
            {
                if (!session.HasSameTarget(row.Profile))
                {
                    continue;
                }

                if (session.IsConnected)
                {
                    connected = true;
                    break;
                }

                if (session.IsConnectionPending)
                {
                    pending = true;
                }
            }

            row.IsConnected = connected;
            row.IsConnectionPending = !connected && pending;
        }
    }

    partial void OnSelectedGroupChanged(HostGroupFilter? value) => Filter();

    partial void OnSearchChanged(string value) => Filter();

    partial void OnIsBatchModeChanged(bool value)
    {
        Destination = string.Empty;
        Filter();
        OnPropertyChanged(nameof(BatchLabel));
    }

    private void Filter()
    {
        var group = SelectedGroup?.Name;
        var search = Search.Trim();
        Rows = [.. _hosts.Where(h =>
        {
            return (group is null || h.Group.EqualsIgnoreCase(group)) && (h.Name.ContainsIgnoreCase(search) || h.Tag.ContainsIgnoreCase(search) || h.Host.ContainsIgnoreCase(search) || h.Group.ContainsIgnoreCase(search));
        }).Select(h => new HostListRow(h, IsBatchMode, UpdateSelection))];
        RefreshActiveHost();
        RefreshConnectionStates();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (_selectingAll)
        {
            return;
        }

        SelectionCount = Rows.Count(row => row.IsSelected);
        OnPropertyChanged(nameof(SelectLabel));
    }

    private HostProfile[] Snapshot() => IsBatchMode ? [.. Rows.Where(row => row.IsSelected).Select(row => row.Profile)] : [];

    [RelayCommand]
    private void ToggleBatch() => IsBatchMode = !IsBatchMode;

    [RelayCommand]
    private void ToggleVisible()
    {
        if (!IsBatchMode)
        {
            return;
        }

        var select = SelectionCount != Rows.Count;
        _selectingAll = true;
        try
        {
            foreach (var row in Rows)
            {
                row.IsSelected = select;
            }
        }
        finally
        {
            _selectingAll = false;
            UpdateSelection();
        }
    }

    [RelayCommand]
    private void MoveSelected()
    {
        if (Destination.HasValue())
        {
            MoveTo(Destination.Trim());
        }
    }

    [RelayCommand]
    private void UngroupSelected() => MoveTo(string.Empty);

    private void MoveTo(string destination)
    {
        var selection = Snapshot().ToHashSet();
        if (selection.Count == 0)
        {
            return;
        }

        // 只修改选中配置的副本。凭据库提交失败时，内存中的组名和选择保持原样。
        var updated = _hosts.Select(host =>
        {
            if (!selection.Contains(host))
            {
                return host;
            }
            var copy = host.Clone();
            copy.Group = destination;
            return copy;
        }).ToList();

        if (!_persist(updated))
        {
            return;
        }
        Reload(updated);
        Destination = string.Empty;
        Log(AppLangResourceKind.HostsMoved, selection.Count, LogLevel.Success);
    }

    [RelayCommand]
    private async Task ConnectSelectedAsync()
    {
        var targets = Snapshot().Where(h => !_sessions.Sessions.Any(s => s.HasSameTarget(h) && s.CanDisconnect)).ToArray();
        // 每个标签独立握手并核对指纹，等待确认或单机失败不阻塞其余主机。
        var results = await Task.WhenAll(targets.Select(ConnectOneAsync));
        var failed = results.Count(success => !success);
        var level = failed == 0 ? LogLevel.Info : LogLevel.Warning;
        _sessions.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceHosts), AppLangResources.Format(AppLangResourceKind.HostsConnectResult, results.Length - failed, failed), level);
    }

    private async Task<bool> ConnectOneAsync(HostProfile target)
    {
        try
        {
            var session = await _sessions.ConnectHostAsync(target);
            return session.IsConnected;
        }
        catch (Exception)
        {
            // 会话保留单机失败原因；汇总不记录第三方异常中的敏感信息。
            return false;
        }
    }

    [RelayCommand]
    private void DisconnectSelected()
    {
        var targets = Snapshot();
        var matches = _sessions.Sessions.Where(s => targets.Any(s.HasSameTarget) && s.CanDisconnect).ToArray();
        foreach (var session in matches)
        {
            session.Disconnect();
        }
        Log(AppLangResourceKind.HostsDisconnected, matches.Length, LogLevel.Info);
    }

    private void Log(AppLangResourceKind message, int count, LogLevel level)
    {
        _sessions.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceHosts), AppLangResources.Format(message, count), level);
    }
}
