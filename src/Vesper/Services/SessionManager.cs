using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TKCode.Terminal.Core;
using Vesper.Models;

namespace Vesper.Services;

public sealed partial class SessionManager : ObservableObject, IDisposable
{
    private const int MaxLogEntries = 500;

    /// <summary>所有打开的终端会话标签页（双向绑定至 DockLayout.DocumentsSource）。</summary>
    public ObservableCollection<SshSessionService> Sessions { get; } = [];

    public ObservableCollection<LogEntry> Logs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveSession))]
    [NotifyPropertyChangedFor(nameof(ActiveSessionSummary))]
    private SshSessionService? _activeSession;

    public bool HasActiveSession => ActiveSession is not null;

    public string ActiveSessionSummary => ActiveSession is null
        ? "未打开会话标签"
        : $"{ActiveSession.StatusBadge} · 共 {Sessions.Count} 个标签";

    /// <summary>是否开启多会话广播键入（向当前终端输入时同步广播至所有已连接的 SSH 会话）。</summary>
    [ObservableProperty]
    private bool _isBroadcastEnabled;

    /// <summary>请求视图层将指定的会话 DockPane 激活并置前。</summary>
    public event Action<SshSessionService>? ActivationRequested;

    public SessionManager()
    {
        Sessions.CollectionChanged += OnSessionsCollectionChanged;
        AppendLog("System", "工作区已就绪。", LogLevel.Info);
    }

    partial void OnActiveSessionChanged(SshSessionService? oldValue, SshSessionService? newValue)
    {
        OnPropertyChanged(nameof(ActiveSessionSummary));
    }

    partial void OnIsBroadcastEnabledChanged(bool value)
    {
        AppendLog(
            "System",
            value ? "已开启多会话广播键入：键盘输入将同步发送至所有已连接的 SSH 会话。" : "已关闭多会话广播键入。",
            value ? LogLevel.Warning : LogLevel.Info);
    }

    public SshSessionService CreateSession(HostProfile profile, bool activate = true)
    {
        var session = new SshSessionService(profile, AppendLog);
        session.StateChanged += OnSessionStateChanged;
        Sessions.Add(session);

        if (activate || ActiveSession is null)
        {
            ActivateSession(session);
        }

        OnPropertyChanged(nameof(ActiveSessionSummary));
        return session;
    }

    public async Task<SshSessionService> ConnectHostAsync(
        HostProfile profile,
        bool forceNewTab = false,
        CancellationToken ct = default)
    {
        SshSessionService session;
        if (!forceNewTab &&
            ActiveSession is { IsConnected: false, IsConnecting: false, IsAgentBusy: false } idle &&
            idle.HasSameTarget(profile))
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
        var entry = new LogEntry(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), source, message, level);
        if (Dispatcher.UIThread.CheckAccess())
        {
            AddLogCore(entry);
        }
        else
        {
            Dispatcher.UIThread.Post(() => AddLogCore(entry));
        }
    }

    public void ClearLogs()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Logs.Clear();
        }
        else
        {
            Dispatcher.UIThread.Post(() => Logs.Clear());
        }
    }

    private void AddLogCore(LogEntry entry)
    {
        Logs.Add(entry);
        while (Logs.Count > MaxLogEntries)
        {
            Logs.RemoveAt(0);
        }
    }

    private void OnSessionStateChanged(SshSessionService session)
    {
        OnPropertyChanged(nameof(ActiveSessionSummary));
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

        OnPropertyChanged(nameof(ActiveSessionSummary));
    }

    private void CleanupSession(SshSessionService session)
    {
        session.StateChanged -= OnSessionStateChanged;
        session.Dispose();

        if (ReferenceEquals(ActiveSession, session))
        {
            ActiveSession = Sessions.LastOrDefault();
        }
        OnPropertyChanged(nameof(ActiveSessionSummary));
    }

    public void Dispose()
    {
        foreach (var session in Sessions.ToArray())
        {
            CleanupSession(session);
        }
        Sessions.Clear();
    }
}
