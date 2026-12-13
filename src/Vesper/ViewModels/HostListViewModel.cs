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
    private HostListRow[] _rows = [];
    private ILookup<HostTarget, HostListRow>? _byTarget;
    private bool _selectingAll;
    private bool _reloading;

    internal HostListViewModel(SessionManager sessions, IReadOnlyList<HostProfile> hosts, Func<List<HostProfile>, bool> persist)
    {
        _sessions = sessions;
        _persist = persist;
        _sessions.SessionStateChanged += RefreshConnectionState;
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
        var previous = SelectedGroup?.Name;
        if (_rows.Length == 0 || !ReferenceEquals(hosts, _hosts))
        {
            _hosts = hosts;
            CreateRows();
        }

        // 更新选项时 Select 可能清空旧选择。等新选择就位再统一筛选一次。
        _reloading = true;
        try
        {
            var names = hosts.Select(h => h.Group).Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            Groups =
            [
                new(null, AppLangResources.Get(AppLangResourceKind.HostsAllGroups)),
                new(string.Empty, AppLangResources.Get(AppLangResourceKind.HostsUngrouped)),
                .. names.Select(g => new HostGroupFilter(g, g)),
            ];
            SelectedGroup = Groups.FirstOrDefault(g => g.Name.EqualsIgnoreCase(previous)) ?? Groups[0];
        }
        finally
        {
            _reloading = false;
        }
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

    private static void UpdateState(IEnumerable<HostListRow> rows, IEnumerable<SshSessionService> sessions)
    {
        var connected = false;
        var pending = false;
        foreach (var session in sessions)
        {
            if (session.IsConnected)
            {
                connected = true;
                break;
            }
            pending |= session.IsConnectionPending;
        }
        foreach (var row in rows)
        {
            row.IsConnected = connected;
            row.IsConnectionPending = !connected && pending;
        }
    }

    private void RefreshConnectionState(HostTarget target)
    {
        _byTarget ??= _rows.ToLookup(row => row.Profile.Target);
        if (_byTarget.Contains(target))
        {
            UpdateState(_byTarget[target], _sessions.AllSessions.Where(session => session.Target == target));
        }
    }

    partial void OnSelectedGroupChanged(HostGroupFilter? value)
    {
        if (!_reloading)
        {
            Filter();
        }
    }

    partial void OnSearchChanged(string value) => Filter();

    partial void OnIsBatchModeChanged(bool value)
    {
        Destination = string.Empty;
        CreateRows();
        Filter();
        OnPropertyChanged(nameof(BatchLabel));
    }

    private void CreateRows()
    {
        Action selectionChanged = UpdateSelection;
        _rows = [.. _hosts.Select(host => new HostListRow(host, IsBatchMode, selectionChanged))];
        _byTarget = null;
        foreach (var group in _sessions.AllSessions.Where(session => session.CanDisconnect).GroupBy(session => session.Target))
        {
            _byTarget ??= _rows.ToLookup(row => row.Profile.Target);
            UpdateState(_byTarget[group.Key], group);
        }
    }

    private void Filter()
    {
        if (HasSelection)
        {
            _selectingAll = true;
            try
            {
                foreach (var row in Rows)
                {
                    row.IsSelected = false;
                }
            }
            finally
            {
                _selectingAll = false;
            }
        }

        var group = SelectedGroup?.Name;
        var search = Search.Trim();
        if (group is null && search.IsEmpty())
        {
            Rows = _rows;
        }
        else
        {
            Rows = [.. _rows.Where(row =>
            {
                var h = row.Profile;
                return (group is null || h.Group.EqualsIgnoreCase(group)) && (h.Name.ContainsIgnoreCase(search) || h.Tag.ContainsIgnoreCase(search) || h.Host.ContainsIgnoreCase(search) || h.Group.ContainsIgnoreCase(search));
            })];
        }
        RefreshActiveHost();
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
        var active = _sessions.Sessions.Where(s => s.CanDisconnect).Select(s => s.Target).ToHashSet();
        var targets = Snapshot().Where(h => !active.Contains(h.Target)).ToArray();
        // 标签独立确认。只请求激活末项，避免连续切换每一个中间标签。
        using var batch = new SemaphoreSlim(8);
        var results = await Task.WhenAll(targets.Select((host, index) => ConnectOneAsync(host, index == targets.Length - 1, batch)));
        var failed = results.Count(success => !success);
        var level = failed == 0 ? LogLevel.Info : LogLevel.Warning;
        _sessions.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceHosts), AppLangResources.Format(AppLangResourceKind.HostsConnectResult, results.Length - failed, failed), level);
    }

    private async Task<bool> ConnectOneAsync(HostProfile target, bool activate, SemaphoreSlim batch)
    {
        try
        {
            var session = await _sessions.ConnectHostAsync(target, false, activate, batch, CancellationToken.None);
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
        var targets = Snapshot().Select(h => h.Target).ToHashSet();
        var matches = _sessions.AllSessions.Where(s => s.CanDisconnect && targets.Contains(s.Target)).ToArray();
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
