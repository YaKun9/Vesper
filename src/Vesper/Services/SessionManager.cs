using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TKCode.Terminal.Core;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Services;

public sealed partial class SessionManager : ObservableObject, IDisposable
{
    private const int MaxLogEntries = 500;
    private long _activationRevision;
    private long _broadcastRevision;
    private Task _closing = Task.CompletedTask;

    public SessionManager()
    {
        Sessions.CollectionChanged += OnSessionsCollectionChanged;
        AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceSystem), AppLangResources.Get(AppLangResourceKind.WorkspaceReady));
    }

    /// <summary>请求视图层将指定的会话 DockPane 激活并置前。</summary>
    public event Action<SshSessionService>? ActivationRequested;

    /// <summary>会话集合或任一会话的连接状态变化时触发。</summary>
    internal event Action<HostTarget>? SessionStateChanged;

    /// <summary>所有打开的终端会话标签页（双向绑定至 DockLayout.DocumentsSource）。</summary>
    public ObservableCollection<SshSessionService> Sessions { get; } = [];

    public ObservableCollection<LogEntry> Logs { get; } = [];

    [ObservableProperty]
    public partial SshSessionService? ActiveSession { get; set; }

    /// <summary>是否开启多会话广播键入（向当前终端输入时同步广播至所有已连接的 SSH 会话）。</summary>
    [ObservableProperty]
    public partial bool IsBroadcastEnabled { get; set; }

    internal AgentDraft UnboundDraft { get; private set; } = new();

    public SshSessionService CreateSession(HostProfile profile, bool activate = true) => CreateSession(profile, activate, null);

    public Task<SshSessionService> ConnectHostAsync(HostProfile profile, bool forceNewTab = false, CancellationToken ct = default) => ConnectHostAsync(profile, forceNewTab, true, null, ct);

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
        if (text.IsEmpty())
        {
            return;
        }
        var data = Encoding.UTF8.GetBytes(text);
        if (source.InputConnectionId is { } sourceId)
        {
            source.WriteToStream(sourceId, data);
        }
        if (!IsBroadcastEnabled)
        {
            return;
        }

        foreach (var session in Sessions)
        {
            if (!ReferenceEquals(session, source) && session.InputConnectionId is { } id)
            {
                session.WriteToStream(id, data);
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
        UnboundDraft.Dispose();
    }

    internal SshSessionService StartConversation(HostProfile profile)
    {
        var draft = UnboundDraft;
        UnboundDraft = new AgentDraft();
        return CreateSession(profile, true, draft);
    }

    internal FullAccessRequest? CaptureFullAccess()
    {
        if (ActiveSession is not { CanGrantFullAccess: true } session || session.InputConnectionId is not { } id)
        {
            return null;
        }
        return new FullAccessRequest(session, _activationRevision, id, AppSettings.Current.Ai);
    }

    internal bool TryGrantFullAccess(FullAccessRequest request) =>
        request.IsCurrent(ActiveSession, _activationRevision) && request.Session.TryGrantFullAccess(request);

    internal Task CloseAsync()
    {
        Dispose();
        return _closing;
    }

    internal async Task<SshSessionService> ConnectHostAsync(HostProfile profile, bool forceNewTab, bool activate, SemaphoreSlim? batch, CancellationToken ct)
    {
        SshSessionService session;
        if (!forceNewTab && ActiveSession is { IsConnected: false, IsConnecting: false, IsAgentBusy: false } idle && idle.HasSameTarget(profile))
        {
            idle.RefreshSameTargetCredentials(profile);
            session = idle;
            if (activate)
            {
                ActivateSession(session);
            }
        }
        else
        {
            session = CreateSession(profile, activate);
        }

        await session.ConnectAsync(batch, ct);
        return session;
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

    internal Action<ReadOnlyMemory<byte>>? CapturePasteBroadcast(SshSessionService source)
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

        var revision = _broadcastRevision;
        return data =>
        {
            if (!IsBroadcastEnabled || revision != _broadcastRevision)
            {
                return;
            }
            foreach (var (session, id) in targets)
            {
                session.WriteToStream(id, data);
            }
        };
    }

    partial void OnActiveSessionChanged(SshSessionService? value) => _activationRevision++;

    partial void OnIsBroadcastEnabledChanged(bool value)
    {
        _broadcastRevision++;
        AppendLog(
            AppLangResources.Get(AppLangResourceKind.LogSourceSystem),
            AppLangResources.Get(value ? AppLangResourceKind.BroadcastEnabled : AppLangResourceKind.BroadcastDisabled),
            value ? LogLevel.Warning : LogLevel.Info);
    }

    private SshSessionService CreateSession(HostProfile profile, bool activate, AgentDraft? draft)
    {
        var session = new SshSessionService(profile, AppendLog) { Draft = draft };
        AssignDockTitle(session);
        session.PropertyChanged += OnSessionPropertyChanged;
        Sessions.Add(session);

        if (activate || ActiveSession is null)
        {
            ActivateSession(session);
        }

        return session;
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
        else if (e.PropertyName is nameof(SshSessionService.IsConnected) or nameof(SshSessionService.IsConnectionPending) or nameof(SshSessionService.PreparingFiles))
        {
            SessionStateChanged?.Invoke(((SshSessionService)sender!).Target);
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

        // 新标签初始为离线，不影响同目标的聚合状态。
        if (e.OldItems is not null)
        {
            foreach (SshSessionService session in e.OldItems)
            {
                SessionStateChanged?.Invoke(session.Target);
            }
        }
    }

    private void CleanupSession(SshSessionService session)
    {
        session.PropertyChanged -= OnSessionPropertyChanged;
        // 关页立即返回，退出时等所有已摘除的会话完成清理。
        var closing = session.DisposeAsync().AsTask();
        _closing = _closing.IsCompletedSuccessfully ? closing : Task.WhenAll(_closing, closing);

        if (ReferenceEquals(ActiveSession, session))
        {
            ActiveSession = Sessions.LastOrDefault();
        }
    }
}
