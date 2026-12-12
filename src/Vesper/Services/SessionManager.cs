using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TKCode.Terminal.Core;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

public sealed partial class SessionManager : ObservableObject, IDisposable
{
    private const int MaxLogEntries = 500;

    public SessionManager()
    {
        Sessions.CollectionChanged += OnSessionsCollectionChanged;
        AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceSystem), AppLangResources.Get(AppLangResourceKind.WorkspaceReady));
    }

    /// <summary>请求视图层将指定的会话 DockPane 激活并置前。</summary>
    public event Action<SshSessionService>? ActivationRequested;

    /// <summary>会话集合或任一会话的连接状态变化时触发。</summary>
    public event Action? SessionStatesChanged;

    /// <summary>所有打开的终端会话标签页（双向绑定至 DockLayout.DocumentsSource）。</summary>
    public ObservableCollection<SshSessionService> Sessions { get; } = [];

    public ObservableCollection<LogEntry> Logs { get; } = [];

    [ObservableProperty]
    public partial SshSessionService? ActiveSession { get; set; }

    /// <summary>是否开启多会话广播键入（向当前终端输入时同步广播至所有已连接的 SSH 会话）。</summary>
    [ObservableProperty]
    public partial bool IsBroadcastEnabled { get; set; }

    public SshSessionService CreateSession(HostProfile profile, bool activate = true)
    {
        var session = new SshSessionService(profile, AppendLog);
        AssignDockTitle(session);
        session.PropertyChanged += OnSessionPropertyChanged;
        Sessions.Add(session);

        if (activate || ActiveSession is null)
        {
            ActivateSession(session);
        }

        return session;
    }

    public async Task<SshSessionService> ConnectHostAsync(HostProfile profile, bool forceNewTab = false, CancellationToken ct = default)
    {
        SshSessionService session;
        if (!forceNewTab && ActiveSession is { IsConnected: false, IsConnecting: false, IsAgentBusy: false } idle && idle.HasSameTarget(profile))
        {
            idle.RefreshSameTargetCredentials(profile);
            session = idle;
            ActivateSession(session);
        }
        else
        {
            session = CreateSession(profile, activate: true);
        }

        await session.ConnectAsync(ct);
        return session;
    }

    public void ActivateSession(SshSessionService? session)
    {
        if (session is null)
        {
            return;
        }

        ActiveSession = session;
        ActivationRequested?.Invoke(session);
    }

    public void CloseSession(SshSessionService? session)
    {
        if (session is null)
        {
            return;
        }

        Sessions.Remove(session); // 集合移除与 Dock 关页共用 OnSessionsCollectionChanged。
    }

    public void RouteKey(SshSessionService source, KeyInput keyInput)
    {
        source.SendKey(keyInput);
        if (!IsBroadcastEnabled)
        {
            return;
        }

        foreach (var session in Sessions)
        {
            if (!ReferenceEquals(session, source) && session.IsConnected)
            {
                session.SendKey(keyInput);
            }
        }
    }

    public void RouteText(SshSessionService source, string text)
    {
        source.SendText(text);
        if (!IsBroadcastEnabled)
        {
            return;
        }

        foreach (var session in Sessions)
        {
            if (!ReferenceEquals(session, source) && session.IsConnected)
            {
                session.SendText(text);
            }
        }
    }

    public void AppendLog(string source, string message, LogLevel level = LogLevel.Info)
    {
        AppLogFile.Current.Write(source, message, level);
        var timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var entry = new LogEntry(timestamp, source, message, level);
        Dispatcher.UIThread.InvokeOrPost(() => AddLogCore(entry));
    }

    public void ClearLogs() => Dispatcher.UIThread.InvokeOrPost(() => Logs.Clear());

    public void Dispose()
    {
        foreach (var session in Sessions.ToArray())
        {
            CleanupSession(session);
        }
        Sessions.Clear();
    }

    internal void ActivateHost(HostProfile profile)
    {
        if (ActiveSession is { } active && active.HasSameTarget(profile))
        {
            ActivateSession(active);
            return;
        }

        // 同一主机有多个标签时，优先返回已连接或正在连接的会话。
        var session = Sessions.LastOrDefault(s => s.CanDisconnect && s.HasSameTarget(profile)) ?? Sessions.LastOrDefault(s => s.HasSameTarget(profile));
        if (session is null)
        {
            CreateSession(profile);
            return;
        }

        ActivateSession(session);
    }

    internal Action<string>? CapturePasteBroadcast(SshSessionService source)
    {
        if (!IsBroadcastEnabled)
        {
            return null;
        }

        // 等待剪贴板期间可能新开标签或重连，广播只发给按键时已连接的原代际。
        List<(SshSessionService Session, long ConnectionId)> targets = [];
        foreach (var session in Sessions)
        {
            if (!ReferenceEquals(session, source) && session.InputConnectionId is { } id)
            {
                targets.Add((session, id));
            }
        }

        return text =>
        {
            if (!IsBroadcastEnabled)
            {
                return;
            }
            foreach (var (session, id) in targets)
            {
                session.SendText(id, text);
            }
        };
    }

    partial void OnIsBroadcastEnabledChanged(bool value)
    {
        AppendLog(
            AppLangResources.Get(AppLangResourceKind.LogSourceSystem),
            AppLangResources.Get(value ? AppLangResourceKind.BroadcastEnabled : AppLangResourceKind.BroadcastDisabled),
            value ? LogLevel.Warning : LogLevel.Info);
    }

    private void AddLogCore(LogEntry entry)
    {
        Logs.Add(entry);
        while (Logs.Count > MaxLogEntries)
        {
            Logs.RemoveAt(0);
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SshSessionService.HostName))
        {
            AssignDockTitle((SshSessionService)sender!);
        }
        else if (e.PropertyName is nameof(SshSessionService.IsConnected) or nameof(SshSessionService.IsConnectionPending))
        {
            SessionStatesChanged?.Invoke();
        }
    }

    private void AssignDockTitle(SshSessionService session)
    {
        // 只为新建或改名的标签分配序号，关闭其他标签不会改变现有标题。
        var titles = Sessions.Where(other => !ReferenceEquals(other, session)).Select(other => other.DockTitle).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var title = session.HostName;
        var number = 1;
        while (titles.Contains(title))
        {
            title = $"{session.HostName} · {++number}";
        }
        session.DockTitle = title;
    }

    private void OnSessionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems)
            {
                if (item is SshSessionService removed)
                {
                    CleanupSession(removed);
                }
            }
        }

        if (ActiveSession is null || !Sessions.Contains(ActiveSession))
        {
            ActiveSession = Sessions.LastOrDefault();
        }

        SessionStatesChanged?.Invoke();
    }

    private void CleanupSession(SshSessionService session)
    {
        session.PropertyChanged -= OnSessionPropertyChanged;
        session.Dispose();

        if (ReferenceEquals(ActiveSession, session))
        {
            ActiveSession = Sessions.LastOrDefault();
        }
    }
}
