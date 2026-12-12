using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Agents.AI;
using TKCode.Arc;
using TKCode.Arc.Localization;
using TKCode.Terminal.Core;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Services;

/// <summary>
/// 单个 SSH 标签页的会话门面，负责 Dock/UI 状态绑定（<see cref="IDockItem"/>、<see cref="ObservableObject"/>）、
/// 原生终端核心（<see cref="TerminalCore"/>、<see cref="InputEncoder"/>）以及 AI 对话与审批状态。
/// 本类不直接持有任何 <c>Renci.SshNet</c> 连接对象，全部网络传输与连接代际由内部 <see cref="SshTransport"/> 独占管理。
/// </summary>
/// <remarks>
/// <para>
/// <b>三把锁的无嵌套锁序</b>：
/// <c>SshTransport._lifecycleLock</c> → <c>_agentLock</c> 为唯一跨锁方向（传输断开时同步回调
/// <c>EndConnectionAgentContext</c> 取消 AI 回合、清空 <see cref="PendingApproval"/> 与 <c>AgentSession</c>；<c>_agentLock</c>
/// 内严禁回调传输层）。<c>_coreLock</c> 与 <c>_lifecycleLock</c> 互不嵌套：读循环线程在 <c>_coreLock</c> 内同步消费
/// 8192 字节复用的读缓冲并捕获不可变 <see cref="FrameSnapshot"/>；<c>_core.Write</c> 触发的 PTY 应答与 OSC 副作用由
/// <c>TerminalEffectsBridge</c> 复制数据后投递到 UI 线程，离开 <c>_coreLock</c> 再按 <c>_outputConnectionId</c> 定向写入或丢弃。
/// <c>_disposeLock</c> 仅串行化 <see cref="Dispose"/> 幂等入口。
/// </para>
/// <para>
/// <b>连接换代与实时状态</b>：同一标签页可反复重连，<see cref="IsConnected"/>/<see cref="IsConnecting"/> 仅作 UI 绑定映射；
/// 跨线程投递到 UI 的状态回调始终在执行当下读取 <c>_transport.State</c>，并按 <c>id == state.Id</c> 丢弃旧连接残留通知。
/// </para>
/// <para>
/// <b>非阻塞关页与释放顺序</b>：同步 <see cref="Dispose"/> 退订事件、调用 <c>_transport.CloseAsync()</c> 并登记
/// <c>_closeTask</c> 后立即返回，绝不在 UI 线程阻塞等 I/O；<see cref="DisposeAsync"/> 复用同一 <c>_closeTask</c>，
/// 由 <c>ReleaseCoreAfterIoAsync</c> 等待握手与读循环全部退出后，再在 <c>_coreLock</c> 内释放 <see cref="InputEncoder"/> 与
/// <see cref="TerminalCore"/>。
/// </para>
/// </remarks>
public sealed partial class SshSessionService : ObservableObject, IDockItem, IDisposable, IAsyncDisposable
{
    private readonly Lock _agentLock = new();
    private readonly Lock _disposeLock = new();
    private readonly Lock _coreLock = new();
    private readonly SshTransport _transport;
    private readonly TerminalCore _core;
    private readonly InputEncoder _inputEncoder = new();
    private readonly Action<string, string, LogLevel>? _logger;
    private readonly AppSettings _settings = AppSettings.Current;
    private TerminalColors _colors;
    private CancellationTokenSource? _agentTurnCts;
    private PendingApprovalItem? _pendingApproval;
    private AgentSession? _agentSession;
    private Task _closeTask = Task.CompletedTask;
    private volatile bool _disposed;
    // 仅在 _coreLock 内使用，标记当前 _core.Write 产生的副作用所属连接。
    private long _outputConnectionId;

    private int _columns = 100;
    private int _rows = 30;
    private int _cellWidth = 8;
    private int _cellHeight = 16;

    public SshSessionService(HostProfile profile, Action<string, string, LogLevel>? logger = null)
    {
        Profile = profile.Clone();
        _logger = logger;
        Title = Profile.Name;

        _colors = _settings.ResolveTerminalColors();
        _transport = new SshTransport(KnownHostsStore.Current, () => _settings.SshKeepAliveSeconds, HostKeyConfirmation.DecideAsync, EndConnectionAgentContext, ResetTerminal, ReceiveOutput, OnTransportChanged);
        _transport.Resize(_columns, _rows, _cellWidth, _cellHeight);
        var effects = new TerminalEffectsBridge(this);
        var size = new TerminalSize(_columns, _rows, _cellWidth, _cellHeight);
        var options = new TerminalCoreOptions(size) { ScrollbackMaxLines = _settings.TerminalScrollbackLines };
        _core = TerminalCore.Create(in options, effects);
        SetCurrentTerminalColors();
        WriteWelcomeBanner();
        ChatMessages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasChatMessages));
        ArcLanguage.Changed += OnLanguageChanged;
        _settings.TerminalColorsChanged += ApplyColorScheme;
    }

    public event Action<FrameSnapshot>? FrameUpdated;

    public HostKeyConfirmation HostKeyConfirmation { get; } = new();

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..8];
    public string DockId => $"doc:ssh-{SessionId}";
    public string HostName => Profile.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DockTitle))]
    public partial string Title { get; set; }

    public string DockTitle => Title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStateText))]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeTone))]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyPropertyChangedFor(nameof(CanDisconnect))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStateText))]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeTone))]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyPropertyChangedFor(nameof(CanDisconnect))]
    public partial bool IsConnecting { get; set; }

    public bool CanConnect => !IsConnecting && !_disposed;

    public bool CanDisconnect => IsConnected || IsConnecting || WaitingAttempt > 0;
    public string EndpointSummary => Profile.EndpointSummary;

    public string ConnectionStateText
    {
        get
        {
            if (IsConnecting)
            {
                return AppLangResources.Get(AppLangResourceKind.Connecting);
            }

            if (WaitingAttempt > 0)
            {
                return AppLangResources.Format(AppLangResourceKind.AutoReconnectWaiting, WaitingAttempt, SshReconnectPlan.Limit);
            }

            var kind = IsConnected ? AppLangResourceKind.Connected : AppLangResourceKind.Disconnected;
            return AppLangResources.Get(kind);
        }
    }

    public BadgeTone ConnectionBadgeTone
    {
        get
        {
            if (IsConnecting || WaitingAttempt > 0)
            {
                return BadgeTone.Warning;
            }

            return IsConnected ? BadgeTone.Success : BadgeTone.Neutral;
        }
    }

    public ObservableCollection<AgentChatMessage> ChatMessages { get; } = [];

    public bool HasChatMessages => ChatMessages.Count > 0;

    [ObservableProperty]
    public partial bool IsAgentBusy { get; set; }

    public PendingApprovalItem? PendingApproval
    {
        get { lock (_agentLock) { return _pendingApproval; } }
        set
        {
            lock (_agentLock)
            {
                if (value is not null)
                {
                    // 与连接失效共用 _agentLock，防止已取消的回合在审批清空后重新写回。
                    _agentTurnCts?.Token.ThrowIfCancellationRequested();
                }
                if (Equals(_pendingApproval, value))
                {
                    return;
                }
                _pendingApproval = value;
            }
            NotifyApprovalChanged();
        }
    }

    public bool HasPendingApproval => PendingApproval is not null;

    public string PendingApprovalRisk
    {
        get
        {
            if (PendingApproval is not { } approval)
            {
                return string.Empty;
            }

            return AppLangResources.Format(AppLangResourceKind.ApprovalRiskSummary, AppLangResources.Get(approval.RiskLevel), approval.ToolName, Profile.Name, Profile.EndpointSummary);
        }
    }

    public string PendingApprovalCommand => PendingApproval?.CommandPreview ?? string.Empty;

    public string PendingApprovalReason => PendingApproval?.Reason ?? string.Empty;
    public bool IsPendingApprovalHighRisk => PendingApproval?.RiskLevel == AppLangResourceKind.HighRisk;
    public bool CanInjectPendingApproval => PendingApproval is { } item && !item.CommandPreview.Any(char.IsControl);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStateText))]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeTone))]
    [NotifyPropertyChangedFor(nameof(CanDisconnect))]
    internal partial int WaitingAttempt { get; set; }

    internal long? InputConnectionId => !_disposed && _transport.State is { IsConnected: true } state ? state.Id : null;

    internal AgentSession? AgentSession
    {
        get { lock (_agentLock) { return _agentSession; } }
        set
        {
            lock (_agentLock)
            {
                _agentTurnCts?.Token.ThrowIfCancellationRequested();
                _agentSession = value;
            }
        }
    }

    private HostProfile Profile { get; }

    public void RefreshSameTargetCredentials(HostProfile updated)
    {
        if (!Profile.HasSameTarget(updated))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.CannotRetargetSession));
        }

        Profile.Name = updated.Name;
        Profile.Tag = updated.Tag;
        Profile.Password = updated.Password;
        Profile.PrivateKeyPath = updated.PrivateKeyPath;
        Profile.PrivateKeyPassphrase = updated.PrivateKeyPassphrase;
        Profile.LegacyCredential = updated.LegacyCredential;
        Profile.AutoReconnect = updated.AutoReconnect;
        _transport.ConfigureReconnect(Profile.Clone());
        RefreshConnectionState();
        OnPropertyChanged(nameof(HostName));
        UpdateTabTitle(null);
    }

    public FrameSnapshot? CaptureFrame(bool force = false)
    {
        lock (_coreLock)
        {
            return _disposed ? null : _core.CaptureFrame(force);
        }
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (Profile.LegacyCredential.IsNotEmpty())
        {
            var message = AppLangResources.Get(AppLangResourceKind.ConfirmLegacyCredentialBeforeConnect);
            ReportConnectionFailure(message, LogLevel.Error);
            throw new InvalidOperationException(message);
        }

        // 握手使用本次连接的配置快照，不读取后续更新的会话凭据。
        var task = _transport.ConnectAsync(Profile.Clone(), ct);
        RefreshConnectionState();
        try
        {
            await task;
        }
        catch (SshTransport.MissingCredentialsException ex)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.MissingSshCredentials), ex);
        }
        catch (SshTransport.PrivateKeyFileNotFoundException ex)
        {
            throw new InvalidOperationException(AppLangResources.Format(AppLangResourceKind.PrivateKeyFileNotFound, ex.FileName!), ex);
        }
        finally
        {
            RefreshConnectionState();
        }
    }

    [RelayCommand]
    public void Disconnect()
    {
        _transport.Disconnect();
        RefreshConnectionState();
    }

    [RelayCommand]
    public void ClearTerminal()
    {
        if (_disposed)
        {
            return;
        }

        if (_transport.State.IsConnected)
        {
            SendText("\x0c");
        }
        else
        {
            lock (_coreLock)
            {
                if (_disposed)
                {
                    return;
                }
                _core.Reset();
                SetCurrentTerminalColors();
            }
            WriteWelcomeBanner();
        }
    }

    public void ResetChat()
    {
        InvalidateAgentContext();
        ChatMessages.Clear();
    }

    public void Resize(int columns, int rows, int cellWidth, int cellHeight)
    {
        if (_disposed)
        {
            return;
        }

        columns = Math.Max(20, columns);
        rows = Math.Max(6, rows);
        cellWidth = Math.Max(1, cellWidth);
        cellHeight = Math.Max(1, cellHeight);
        if (columns == _columns && rows == _rows && cellWidth == _cellWidth && cellHeight == _cellHeight)
        {
            return;
        }

        _columns = columns;
        _rows = rows;
        _cellWidth = cellWidth;
        _cellHeight = cellHeight;

        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
            _core.Resize(new TerminalSize(_columns, _rows, _cellWidth, _cellHeight));
            PublishFrame(force: true);
        }

        try
        {
            _transport.Resize(columns, rows, cellWidth, cellHeight);
        }
        catch (Exception ex)
        {
            Log(AppLangResources.Format(AppLangResourceKind.TerminalResizeFailed, ex.Message), LogLevel.Warning);
        }
    }

    public void SendKey(KeyInput keyInput)
    {
        var state = _transport.State;
        if (_disposed || !state.IsConnected)
        {
            return;
        }

        Span<byte> buffer = stackalloc byte[128];
        int written;
        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
            var modes = _core.ReadInputModes();
            _inputEncoder.Apply(in modes);
            written = _inputEncoder.EncodeKey(in keyInput, buffer);
        }

        if (written > 0)
        {
            WriteToStream(state.Id, buffer[..written]);
        }
    }

    public void SendText(string text)
    {
        if (InputConnectionId is { } id && text.IsNotEmpty())
        {
            SendText(id, text);
        }
    }

    public void SendCommandToTerminal(string command)
    {
        var normalized = command.TrimEnd('\r', '\n') + "\n";
        SendText(normalized);
    }

    public void WriteLocalAnsi(string ansiText)
    {
        if (_disposed)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(ansiText);
        var state = _transport.State;
        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
            _outputConnectionId = state.IsConnected ? state.Id : 0;
            _core.Write(bytes);
            PublishFrame(force: false);
        }
    }

    public string ReadTerminalTail(int maxLines = 80)
    {
        string raw;
        lock (_coreLock)
        {
            if (_disposed)
            {
                return string.Empty;
            }
            raw = _core.FormatPlainText();
        }

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        var nonEmptyEnd = lines.Length;
        while (nonEmptyEnd > 0 && lines[nonEmptyEnd - 1].IsBlank())
        {
            nonEmptyEnd--;
        }

        var take = Math.Clamp(maxLines, 10, 300);
        var start = Math.Max(0, nonEmptyEnd - take);
        var tail = string.Join('\n', lines[start..nonEmptyEnd]);
        return SensitiveDataRedactor.Redact(tail);
    }

    public async Task<(int ExitCode, string Output, string Error)> ExecuteRemoteCommandAsync(string command, CancellationToken ct = default)
    {
        try
        {
            var (exitCode, output, error) = await _transport.ExecuteRemoteCommandAsync(command, ct);
            return (exitCode, SensitiveDataRedactor.Redact(output), SensitiveDataRedactor.Redact(error));
        }
        catch (SshTransport.NotConnectedException ex)
        {
            throw new InvalidOperationException(AppLangResources.Format(AppLangResourceKind.SessionNotConnected, Profile.Name), ex);
        }
    }

    public async Task<string> ReadRemoteFileAsync(string remotePath, CancellationToken ct = default)
    {
        try
        {
            return SensitiveDataRedactor.Redact(await _transport.ReadRemoteFileAsync(remotePath, ct));
        }
        catch (SshTransport.NotConnectedException ex)
        {
            throw new InvalidOperationException(AppLangResources.Format(AppLangResourceKind.SessionSftpNotConnected, Profile.Name), ex);
        }
    }

    public void Dispose()
    {
        lock (_disposeLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _settings.TerminalColorsChanged -= ApplyColorScheme;
            ArcLanguage.Changed -= OnLanguageChanged;
            _closeTask = ReleaseCoreAfterIoAsync(_transport.CloseAsync());
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return new ValueTask(_closeTask);
    }

    internal void SendText(long connectionId, string text) => WriteToStream(connectionId, Encoding.UTF8.GetBytes(text));

    internal SftpWorkspace? OpenFiles() => _transport.OpenFiles();

    internal bool HasSameTarget(HostProfile profile) => Profile.HasSameTarget(profile);

    // 原主机被删除或换址时保留已连接的标签页，但不再使用旧目标的凭据自动发起连接。
    internal void DisableAutoReconnect()
    {
        Profile.AutoReconnect = false;
        _transport.ConfigureReconnect(Profile.Clone());
        RefreshConnectionState();
    }

    internal void RegisterAgentTurn(CancellationTokenSource turn)
    {
        lock (_agentLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _agentTurnCts = turn;
        }
    }

    internal void UnregisterAgentTurn(CancellationTokenSource turn)
    {
        lock (_agentLock)
        {
            if (ReferenceEquals(_agentTurnCts, turn))
            {
                _agentTurnCts = null;
            }
        }
    }

    internal void CancelAgentTurn()
    {
        lock (_agentLock)
        {
            _agentTurnCts?.Cancel();
        }
    }

    internal void InvalidateAgentContext()
    {
        lock (_agentLock)
        {
            _agentTurnCts?.Cancel();
            ClearAgentContext();
        }
    }

    internal void ApplyColorScheme()
    {
        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
            _colors = _settings.ResolveTerminalColors();
            SetCurrentTerminalColors();
            PublishFrame(force: true);
        }
    }

    internal void ScrollViewport(long lines)
    {
        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
            _core.ScrollViewport(ViewportScroll.Lines(lines));
            PublishFrame(force: true);
        }
    }

    // 传输层在 _lifecycleLock 内调用此方法：这里可以取 _agentLock，反向不能在 _agentLock 内访问传输层。
    private Task EndConnectionAgentContext()
    {
        lock (_agentLock)
        {
            // 立即标记取消，但不在传输锁或关页线程里执行外部取消回调。
            var canceled = _agentTurnCts?.CancelAsync() ?? Task.CompletedTask;
            ClearAgentContext();
            return canceled;
        }
    }

    private void ClearAgentContext()
    {
        _agentSession = null;
        if (_pendingApproval is not null)
        {
            _pendingApproval = null;
            // 数据立即失效；只有绑定通知排入 UI 队列，不在那里再次修改审批。
            Dispatcher.UIThread.Post(NotifyApprovalChanged);
        }
    }

    private void WriteToStream(long connectionId, ReadOnlySpan<byte> data)
    {
        try
        {
            _transport.Write(connectionId, data);
        }
        catch (Exception ex)
        {
            Log(AppLangResources.Format(AppLangResourceKind.TerminalWriteFailed, ex.Message), LogLevel.Error);
        }
    }

    private void NotifyApprovalChanged()
    {
        OnPropertyChanged(nameof(PendingApproval));
        OnPropertyChanged(nameof(HasPendingApproval));
        OnPropertyChanged(nameof(PendingApprovalRisk));
        OnPropertyChanged(nameof(PendingApprovalCommand));
        OnPropertyChanged(nameof(PendingApprovalReason));
        OnPropertyChanged(nameof(IsPendingApprovalHighRisk));
        OnPropertyChanged(nameof(CanInjectPendingApproval));
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ConnectionStateText));
        OnPropertyChanged(nameof(PendingApprovalRisk));
        foreach (var message in ChatMessages.Where(message => message.HasToolCalls))
        {
            message.RefreshToolCallSummary();
        }
    }

    [RelayCommand]
    private async Task Connect(CancellationToken ct)
    {
        try
        {
            await ConnectAsync(ct);
        }
        catch (Exception)
        {
            // 传输状态通知已把失败原因写入当前终端与日志，按钮不再把异常抛到 UI 线程。
        }
    }

    private void ResetTerminal(CancellationToken ct)
    {
        lock (_coreLock)
        {
            if (!_disposed && !ct.IsCancellationRequested)
            {
                _outputConnectionId = 0;
                _core.Reset();
                SetCurrentTerminalColors();
            }
        }
    }

    private void ReceiveOutput(long connectionId, ReadOnlySpan<byte> bytes, CancellationToken ct)
    {
        lock (_coreLock)
        {
            if (!_disposed && !ct.IsCancellationRequested)
            {
                _outputConnectionId = connectionId;
                _core.Write(bytes);
                PublishFrame(force: false);
            }
        }
    }

    private void SetCurrentTerminalColors() => _core.SetDefaultColors(_colors.Palette, _colors.Scheme);

    // 在 _coreLock 内按捕获顺序投递；视图订阅只排队渲染，避免 SSH 输出的旧帧覆写新配色。
    private void PublishFrame(bool force)
    {
        if (_core.CaptureFrame(force) is { } snapshot)
        {
            FrameUpdated?.Invoke(snapshot);
        }
    }

    private void RefreshConnectionState()
    {
        // 到 UI 线程再读取真实状态，避免排队中的旧状态覆盖重连结果。
        Dispatcher.UIThread.InvokeOrPost(() =>
        {
            var state = _transport.State;
            WaitingAttempt = state.WaitingAttempt;
            IsConnecting = state.IsConnecting;
            IsConnected = state.IsConnected;
        });
    }

    private void OnTransportChanged(long id, SshTransportChange change, Exception? error)
    {
        if (change == SshTransportChange.SftpHostKeyRejected)
        {
            // 安全事件属于原端点和连接代际，写入全局日志无需等待标签页的 UI 状态。
            _logger?.Invoke($"{EndpointSummary} [{SessionId}/{id}]", AppLangResources.Get(AppLangResourceKind.SftpKeyChanged), LogLevel.Warning);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            RefreshConnectionState();
            var state = _transport.State;
            if (change == SshTransportChange.Disconnected)
            {
                Log(AppLangResources.Format(AppLangResourceKind.DisconnectedFromHost, Profile.Name, Profile.EndpointSummary), LogLevel.Info);
            }
            if (id != state.Id || _disposed)
            {
                return;
            }

            switch (change)
            {
                case SshTransportChange.Connecting:
                    UpdateTabTitle(null);
                    Log(AppLangResources.Format(AppLangResourceKind.ConnectingToHost, Profile.EndpointSummary), LogLevel.Info);
                    if (state.IsConnecting)
                    {
                        var connecting = AppLangResources.Format(AppLangResourceKind.ConnectingToHost, $"\x1b[1m{Profile.Name} ({Profile.EndpointSummary})\x1b[0m");
                        WriteLocalAnsi($"\r\n\x1b[36m[Vesper]\x1b[0m {connecting}\r\n");
                    }
                    break;
                case SshTransportChange.Connected:
                    Log(AppLangResources.Format(AppLangResourceKind.ConnectedToHost, Profile.Name, Profile.EndpointSummary), LogLevel.Success);
                    break;
                case SshTransportChange.Disconnected:
                    UpdateTabTitle(null);
                    var disconnected = AppLangResources.Format(AppLangResourceKind.DisconnectedFromEndpoint, Profile.EndpointSummary);
                    WriteLocalAnsi($"\r\n\x1b[33m[Vesper] {disconnected}\x1b[0m\r\n");
                    break;
                case SshTransportChange.Canceled:
                    Log(AppLangResources.Format(AppLangResourceKind.HostConnectionCanceled, Profile.Name, Profile.EndpointSummary), error is HostKeyDeclinedException ? LogLevel.Warning : LogLevel.Info);
                    var canceled = AppLangResources.Get(AppLangResourceKind.ConnectionCanceled);
                    WriteLocalAnsi($"\r\n\x1b[33m[Vesper] {canceled}\x1b[0m\r\n");
                    break;
                case SshTransportChange.Failed:
                    var message = error switch
                    {
                        SshTransport.MissingCredentialsException => AppLangResources.Get(AppLangResourceKind.MissingSshCredentials),
                        SshTransport.PrivateKeyFileNotFoundException missingKey => AppLangResources.Format(AppLangResourceKind.PrivateKeyFileNotFound, missingKey.FileName!),
                        System.Text.Json.JsonException => AppLangResources.Get(AppLangResourceKind.InvalidKnownHosts),
                        TrustConflictException => AppLangResources.Get(AppLangResourceKind.HostTrustConflict),
                        HostKeyChangedException => AppLangResources.Get(AppLangResourceKind.HostKeyChanged),
                        _ => error!.Message,
                    };
                    ReportConnectionFailure(message, error is TrustConflictException ? LogLevel.Warning : LogLevel.Error);
                    break;
                case SshTransportChange.SftpUnavailable:
                    Log(AppLangResources.Format(AppLangResourceKind.SftpUnavailable, error!.Message), LogLevel.Warning);
                    break;
                case SshTransportChange.ResizeFailed:
                    Log(AppLangResources.Format(AppLangResourceKind.TerminalResizeFailed, error!.Message), LogLevel.Warning);
                    break;
                case SshTransportChange.RetryScheduled when state.WaitingAttempt > 0:
                    var attempt = state.WaitingAttempt;
                    Log(AppLangResources.Format(AppLangResourceKind.AutoReconnectScheduled, SshReconnectPlan.DelaySeconds(attempt), attempt, SshReconnectPlan.Limit), LogLevel.Info);
                    break;
                case SshTransportChange.RetryExhausted:
                    Log(AppLangResources.Get(AppLangResourceKind.AutoReconnectExhausted), LogLevel.Warning);
                    break;
                case SshTransportChange.RetryStopped:
                    Log(AppLangResources.Get(AppLangResourceKind.AutoReconnectStopped), LogLevel.Info);
                    break;
                case SshTransportChange.ReadInterrupted:
                    var reason = error is HostKeyChangedException ? AppLangResources.Get(AppLangResourceKind.HostKeyChanged) : error!.Message;
                    Log(AppLangResources.Format(AppLangResourceKind.SshReadInterrupted, reason), LogLevel.Warning);
                    var interrupted = AppLangResources.Format(AppLangResourceKind.ConnectionInterrupted, reason);
                    WriteLocalAnsi($"\r\n\x1b[31m[Vesper] {interrupted}\x1b[0m\r\n");
                    break;
            }
        });
    }

    private void ReportConnectionFailure(string message, LogLevel level)
    {
        var failure = AppLangResources.Format(AppLangResourceKind.ConnectionFailed, message);
        Log(failure, level);
        WriteLocalAnsi($"\r\n\x1b[31m[Vesper] {failure}\x1b[0m\r\n");
    }

    private void UpdateTabTitle(string? remoteOscTitle)
    {
        Title = remoteOscTitle.IsBlank() ? Profile.Name : $"{Profile.Name} · {remoteOscTitle.Trim()}";
    }

    private void Log(string message, LogLevel level) => _logger?.Invoke(Profile.Name, message, level);

    private void WriteWelcomeBanner()
    {
        var session = AppLangResources.Format(AppLangResourceKind.TerminalWelcomeSession, Profile.Name, Profile.EndpointSummary, SessionId);
        var hint = AppLangResources.Get(AppLangResourceKind.TerminalWelcomeHint);
        WriteLocalAnsi(
            "\x1b[1;36m _    __                         \r\n" +
            "| |  / /__  _________  ___  _____\r\n" +
            "| | / / _ \\/ ___/ __ \\/ _ \\/ ___/\r\n" +
            "| |/ /  __(__  ) /_/ /  __/ /    \r\n" +
            "|___/\\___/____/ .___/\\___/_/     \r\n" +
            "             /_/                 \x1b[0m\r\n\r\n" +
            $"\x1b[90m{session}\x1b[0m\r\n" +
            $"{hint}\r\n\r\n");
    }

    private async Task ReleaseCoreAfterIoAsync(Task closed)
    {
        try
        {
            // 即使网络任务已完成，也把原生资源释放移出同步关页调用栈。
            await closed.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
        finally
        {
            lock (_coreLock)
            {
                _inputEncoder.Dispose();
                _core.Dispose();
            }
        }
    }

    private sealed class TerminalEffectsBridge(SshSessionService owner) : ITerminalEffects
    {
        public void WriteToPty(ReadOnlySpan<byte> reply)
        {
            // 原生回调在 _coreLock 内同步触发；复制应答后投递，避免持有终端锁时同步获取传输锁。
            var bytes = reply.ToArray();
            var id = owner._outputConnectionId;
            Dispatcher.UIThread.Post(() => owner.WriteToStream(id, bytes));
        }

        public void Bell() { }

        public void TitleChanged(string title) => PostForCurrentStream(() => owner.UpdateTabTitle(title));

        public void WorkingDirectoryChanged(string raw) { }

        public ClipboardWriteResult ClipboardWrite(ClipboardTarget target, string mime, ReadOnlySpan<byte> data) => default;

        public ClipboardReadDecision ClipboardRead(in PendingClipboardRead request) => default;

        public void Notification(string title, string body)
        {
            PostForCurrentStream(() => owner.Log($"{title}: {body}", LogLevel.Info));
        }

        public void Progress(ProgressState state, int? percent) { }

        public void SemanticPrompt(in SemanticPromptEvent e) { }

        public void RenderHold(bool hold) { }

        public void ResizeWindowRequested(int columns, int rows) { }

        public void FullReset() { }

        public void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated) { }

        private void PostForCurrentStream(Action effect)
        {
            // 原生终端在 _core.Write 内同步回调。退出锁后执行，并丢弃旧连接排队的效果。
            var id = owner._outputConnectionId;
            Dispatcher.UIThread.Post(() =>
            {
                if (owner._transport.State is { IsConnected: true } state && state.Id == id)
                {
                    effect();
                }
            });
        }
    }
}
