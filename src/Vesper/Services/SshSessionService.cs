using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Agents.AI;
using Renci.SshNet;
using TKCode.Arc;
using TKCode.Arc.Localization;
using TKCode.Terminal.Core;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;

namespace Vesper.Services;

public sealed partial class SshSessionService : ObservableObject, IDockItem, IDisposable, IAsyncDisposable
{
    private readonly object _coreLock = new();
    private readonly TerminalCore _core;
    private readonly InputEncoder _inputEncoder = new();
    private readonly TerminalEffectsBridge _effects;
    private readonly Action<string, string, LogLevel>? _logger;
    private readonly AppSettings _settings = AppSettings.Current;

    private SshClient? _sshClient;
    private SftpClient? _sftpClient;
    private ShellStream? _shellStream;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _readCts;
    private CancellationTokenSource? _agentTurnCts;
    private Task _connectTask = Task.CompletedTask;
    private Task _readTask = Task.CompletedTask;
    private Task _closeTask = Task.CompletedTask;
    private bool _disposed;

    private int _columns = 100;
    private int _rows = 30;
    private int _cellWidth = 8;
    private int _cellHeight = 16;

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..8];
    public string DockId => $"doc:ssh-{SessionId}";
    private HostProfile Profile { get; }
    public string HostName => Profile.Name;
    internal bool HasSameTarget(HostProfile profile) => Profile.HasSameTarget(profile);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DockTitle))]
    private string _title;

    public string DockTitle => Title;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStateText))]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeTone))]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyPropertyChangedFor(nameof(CanDisconnect))]
    private bool _isConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStateText))]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeTone))]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyPropertyChangedFor(nameof(CanDisconnect))]
    private bool _isConnecting;

    public bool CanConnect => !IsConnecting && !_disposed;
    public bool CanDisconnect => IsConnected || IsConnecting;
    public string EndpointSummary => Profile.EndpointSummary;

    public string ConnectionStateText => AppLangResources.Get(IsConnecting
        ? AppLangResourceKind.Connecting
        : (IsConnected ? AppLangResourceKind.Connected : AppLangResourceKind.Disconnected));

    public BadgeTone ConnectionBadgeTone => IsConnecting
        ? BadgeTone.Warning
        : (IsConnected ? BadgeTone.Success : BadgeTone.Neutral);

    public ObservableCollection<AgentChatMessage> ChatMessages { get; } = [];
    public bool HasChatMessages => ChatMessages.Count > 0;

    internal AgentSession? AgentSession { get; set; }

    [ObservableProperty]
    private bool _isAgentBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingApproval))]
    [NotifyPropertyChangedFor(nameof(PendingApprovalRisk))]
    [NotifyPropertyChangedFor(nameof(PendingApprovalCommand))]
    [NotifyPropertyChangedFor(nameof(PendingApprovalReason))]
    [NotifyPropertyChangedFor(nameof(IsPendingApprovalHighRisk))]
    [NotifyPropertyChangedFor(nameof(CanInjectPendingApproval))]
    private PendingApprovalItem? _pendingApproval;

    public bool HasPendingApproval => PendingApproval is not null;

    public string PendingApprovalRisk => PendingApproval is { } approval
        ? AppLangResources.Format(
            AppLangResourceKind.ApprovalRiskSummary,
            AppLangResources.Get(approval.RiskLevel), approval.ToolName, Profile.Name, Profile.EndpointSummary)
        : string.Empty;

    public string PendingApprovalCommand => PendingApproval?.CommandPreview ?? string.Empty;
    public string PendingApprovalReason => PendingApproval?.Reason ?? string.Empty;
    public bool IsPendingApprovalHighRisk => PendingApproval?.RiskLevel == AppLangResourceKind.HighRisk;
    public bool CanInjectPendingApproval =>
        PendingApproval is { } item && !item.CommandPreview.Any(char.IsControl);

    public event Action<FrameSnapshot>? FrameUpdated;

    public SshSessionService(HostProfile profile, Action<string, string, LogLevel>? logger = null)
    {
        Profile = profile.Clone();
        _logger = logger;
        _title = Profile.Name;

        _effects = new TerminalEffectsBridge(this);
        var options = new TerminalCoreOptions(new TerminalSize(_columns, _rows, _cellWidth, _cellHeight))
        {
            ScrollbackMaxLines = _settings.TerminalScrollbackLines
        };
        _core = TerminalCore.Create(in options, _effects);
        SetCurrentTerminalColors();
        WriteWelcomeBanner();
        ChatMessages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasChatMessages));
        ArcLanguage.Changed += OnLanguageChanged;
        _settings.TerminalColorsChanged += ApplyColorScheme;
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
        OnPropertyChanged(nameof(HostName));
        UpdateTabTitle(null);
    }

    internal CancellationToken AgentCancellation => (_agentTurnCts ??= new()).Token;

    internal void CancelAgentTurn()
    {
        if (IsAgentBusy)
        {
            (_agentTurnCts ??= new()).Cancel();
        }
    }

    partial void OnIsAgentBusyChanged(bool value)
    {
        if (!value)
        {
            _agentTurnCts?.Dispose();
            _agentTurnCts = null;
        }
    }

    internal void InvalidateAgentContext()
    {
        _agentTurnCts?.Cancel();
        _agentTurnCts?.Dispose();
        _agentTurnCts = null;
        PendingApproval = null;
        AgentSession = null;
    }

    public FrameSnapshot? CaptureFrame(bool force = false)
    {
        lock (_coreLock)
        {
            return _disposed ? null : _core.CaptureFrame(force);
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
            // ConnectCoreAsync 已把失败原因写入当前终端与日志，按钮不再把异常抛到 UI 线程。
        }
    }

    public Task ConnectAsync(CancellationToken ct = default)
    {
        if (IsConnecting || _disposed)
        {
            return _connectTask;
        }

        return _connectTask = ConnectCoreAsync(ct);
    }

    private async Task ConnectCoreAsync(CancellationToken ct)
    {
        Disconnect();

        var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _connectCts = connectCts;
        var token = connectCts.Token;

        SetConnectingState(true);
        Log(AppLangResources.Format(AppLangResourceKind.ConnectingToHost, Profile.EndpointSummary), LogLevel.Info);
        var connecting = AppLangResources.Format(
            AppLangResourceKind.ConnectingToHost, $"\x1b[1m{Profile.Name} ({Profile.EndpointSummary})\x1b[0m");
        WriteLocalAnsi($"\r\n\x1b[36m[Vesper]\x1b[0m {connecting}\r\n");

        SshClient? client = null;
        ShellStream? stream = null;
        SftpClient? sftp = null;

        try
        {
            await _readTask;
            token.ThrowIfCancellationRequested();
            var authMethods = BuildAuthMethods(Profile);
            var connInfo = new ConnectionInfo(Profile.Host, Profile.Port, Profile.Username, authMethods)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };

            client = new SshClient(connInfo);
            await client.ConnectAsync(token);

            if (_disposed || token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            stream = client.CreateShellStream(
                terminalName: "xterm-256color",
                columns: (uint)_columns,
                rows: (uint)_rows,
                width: (uint)(_columns * _cellWidth),
                height: (uint)(_rows * _cellHeight),
                bufferSize: 4096);

            try
            {
                sftp = new SftpClient(connInfo);
                await sftp.ConnectAsync(token);
            }
            catch (OperationCanceledException) when (_disposed || token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                DisposeTempResources(null, sftp, null);
                sftp = null;
                Log(AppLangResources.Format(AppLangResourceKind.SftpUnavailable, ex.Message), LogLevel.Warning);
            }

            lock (_coreLock)
            {
                if (_disposed || token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }
                _core.Reset();
                SetCurrentTerminalColors();
            }

            _sshClient = client;
            _shellStream = stream;
            _sftpClient = sftp;
            client = null;
            stream = null;
            sftp = null;

            _readCts = new CancellationTokenSource();
            var readStream = _shellStream;
            var readToken = _readCts.Token;
            _readTask = Task.Run(() => ReadLoopAsync(readStream, readToken), CancellationToken.None);

            SetConnectedState(true);
            Log(AppLangResources.Format(
                AppLangResourceKind.ConnectedToHost, Profile.Name, Profile.EndpointSummary), LogLevel.Success);
        }
        catch (OperationCanceledException)
        {
            SetConnectedState(false);
            if (!_disposed)
            {
                Log(AppLangResources.Format(
                    AppLangResourceKind.HostConnectionCanceled, Profile.Name, Profile.EndpointSummary), LogLevel.Info);
                var canceled = AppLangResources.Get(AppLangResourceKind.ConnectionCanceled);
                WriteLocalAnsi($"\r\n\x1b[33m[Vesper] {canceled}\x1b[0m\r\n");
            }
        }
        catch (Exception ex)
        {
            SetConnectedState(false);
            var failure = AppLangResources.Format(AppLangResourceKind.ConnectionFailed, ex.Message);
            Log(failure, LogLevel.Error);
            WriteLocalAnsi($"\r\n\x1b[31m[Vesper] {failure}\x1b[0m\r\n");
            throw;
        }
        finally
        {
            DisposeTempResources(stream, sftp, client);
            if (ReferenceEquals(_connectCts, connectCts))
            {
                _connectCts = null;
            }
            connectCts.Dispose();
            SetConnectingState(false);
        }
    }

    [RelayCommand]
    public void Disconnect()
    {
        var wasConnectedOrConnecting = _sshClient is not null || IsConnected || IsConnecting;

        _connectCts?.Cancel();

        InvalidateAgentContext();

        _readCts?.Cancel();
        _readCts?.Dispose();
        _readCts = null;

        DisposeTempResources(_shellStream, _sftpClient, _sshClient);
        _shellStream = null;
        _sftpClient = null;
        _sshClient = null;

        SetConnectedState(false);

        if (wasConnectedOrConnecting)
        {
            Log(AppLangResources.Format(
                AppLangResourceKind.DisconnectedFromHost, Profile.Name, Profile.EndpointSummary), LogLevel.Info);
            if (!_disposed)
            {
                var disconnected = AppLangResources.Format(
                    AppLangResourceKind.DisconnectedFromEndpoint, Profile.EndpointSummary);
                WriteLocalAnsi($"\r\n\x1b[33m[Vesper] {disconnected}\x1b[0m\r\n");
            }
        }
    }

    [RelayCommand]
    public void ClearTerminal()
    {
        if (_disposed)
        {
            return;
        }

        if (IsConnected)
        {
            SendText("\x0c");
        }
        else
        {
            lock (_coreLock)
            {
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

    internal void ApplyColorScheme()
    {
        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
            SetCurrentTerminalColors();
            PublishFrame(force: true);
        }
    }

    private void SetCurrentTerminalColors()
    {
        var colors = _settings.ResolveTerminalColors();
        _core.SetDefaultColors(colors.Palette, colors.Scheme);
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

    // 在 _coreLock 内按捕获顺序投递；视图订阅只排队渲染，避免 SSH 输出的旧帧覆写新配色。
    private void PublishFrame(bool force)
    {
        if (_core.CaptureFrame(force) is { } snapshot)
        {
            FrameUpdated?.Invoke(snapshot);
        }
    }

    public void Resize(int columns, int rows, int cellWidth, int cellHeight)
    {
        if (_disposed)
        {
            return;
        }

        columns = Math.Max(20, columns);
        rows = Math.Max(6, rows);
        if (columns == _columns && rows == _rows && cellWidth == _cellWidth && cellHeight == _cellHeight)
        {
            return;
        }

        _columns = columns;
        _rows = rows;
        _cellWidth = Math.Max(1, cellWidth);
        _cellHeight = Math.Max(1, cellHeight);

        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
            _core.Resize(new TerminalSize(_columns, _rows, _cellWidth, _cellHeight));
            PublishFrame(force: true);
        }

        if (_shellStream is not null && IsConnected)
        {
            try
            {
                _shellStream.ChangeWindowSize(
                    (uint)_columns,
                    (uint)_rows,
                    (uint)(_columns * _cellWidth),
                    (uint)(_rows * _cellHeight));
            }
            catch (Exception ex)
            {
                Log(AppLangResources.Format(AppLangResourceKind.TerminalResizeFailed, ex.Message), LogLevel.Warning);
            }
        }
    }

    public void SendKey(KeyInput keyInput)
    {
        if (_disposed || !IsConnected || _shellStream is null)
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
            WriteToStream(buffer[..written]);
        }
    }

    public void SendText(string text)
    {
        if (_disposed || string.IsNullOrEmpty(text))
        {
            return;
        }

        if (!IsConnected || _shellStream is null)
        {
            WriteLocalAnsi(text);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        WriteToStream(bytes);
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
        lock (_coreLock)
        {
            if (_disposed)
            {
                return;
            }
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
        while (nonEmptyEnd > 0 && string.IsNullOrWhiteSpace(lines[nonEmptyEnd - 1]))
        {
            nonEmptyEnd--;
        }

        var take = Math.Clamp(maxLines, 10, 300);
        var start = Math.Max(0, nonEmptyEnd - take);
        var tail = string.Join('\n', lines[start..nonEmptyEnd]);
        return SensitiveDataRedactor.Redact(tail);
    }

    public async Task<(int ExitCode, string Output, string Error)> ExecuteRemoteCommandAsync(
        string command,
        CancellationToken ct = default)
    {
        if (_disposed || _sshClient is not { IsConnected: true })
        {
            throw new InvalidOperationException(
                AppLangResources.Format(AppLangResourceKind.SessionNotConnected, Profile.Name));
        }

        using var cmd = _sshClient.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(30);
        await cmd.ExecuteAsync(ct);

        var stdout = SensitiveDataRedactor.Redact(cmd.Result ?? string.Empty);
        var stderr = SensitiveDataRedactor.Redact(cmd.Error ?? string.Empty);
        return (cmd.ExitStatus ?? -1, stdout, stderr);
    }

    public async Task<string> ReadRemoteFileAsync(string remotePath, CancellationToken ct = default)
    {
        if (_disposed || _sftpClient is not { IsConnected: true } client)
        {
            throw new InvalidOperationException(
                AppLangResources.Format(AppLangResourceKind.SessionSftpNotConnected, Profile.Name));
        }

        using var stream = await client.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, ct);
        var buffer = new byte[128 * 1024];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        // 保留 StreamReader 的 BOM 检测，限制的是远端读取字节而非解码后的字符。
        using var reader = new StreamReader(new MemoryStream(buffer, 0, count), Encoding.UTF8);
        return SensitiveDataRedactor.Redact(reader.ReadToEnd());
    }

    private async Task ReadLoopAsync(ShellStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), ct);
                if (read <= 0)
                {
                    break;
                }

                lock (_coreLock)
                {
                    if (_disposed || ct.IsCancellationRequested)
                    {
                        break;
                    }
                    _core.Write(buffer.AsSpan(0, read));
                    PublishFrame(force: false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 主动断开或销毁会话触发的读取取消属于正常生命周期结束。
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.Resume();
            if (!_disposed && !ct.IsCancellationRequested)
            {
                Log(AppLangResources.Format(AppLangResourceKind.SshReadInterrupted, ex.Message), LogLevel.Warning);
                var interrupted = AppLangResources.Format(AppLangResourceKind.ConnectionInterrupted, ex.Message);
                WriteLocalAnsi($"\r\n\x1b[31m[Vesper] {interrupted}\x1b[0m\r\n");
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested && !_disposed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_shellStream, stream))
                    {
                        Disconnect();
                    }
                });
            }
        }
    }

    internal void WriteToStream(ReadOnlySpan<byte> data)
    {
        if (_disposed || _shellStream is null || data.IsEmpty)
        {
            return;
        }

        try
        {
            _shellStream.Write(data.ToArray(), 0, data.Length);
            _shellStream.Flush();
        }
        catch (Exception ex)
        {
            Log(AppLangResources.Format(AppLangResourceKind.TerminalWriteFailed, ex.Message), LogLevel.Error);
        }
    }

    private static void DisposeTempResources(ShellStream? stream, SftpClient? sftp, SshClient? client)
    {
        try
        {
            stream?.Dispose();
        }
        catch (Exception)
        {
            // 半途取消连接时清理临时 ShellStream 的异常可安全忽略。
        }

        try
        {
            sftp?.Disconnect();
        }
        catch (Exception)
        {
            // 半途取消连接时断开临时 SftpClient 的异常可安全忽略。
        }

        try
        {
            sftp?.Dispose();
        }
        catch (Exception)
        {
            // 半途取消连接时释放临时 SftpClient 的异常可安全忽略。
        }

        try
        {
            client?.Disconnect();
        }
        catch (Exception)
        {
            // 半途取消连接时断开临时 SshClient 的异常可安全忽略。
        }

        try
        {
            client?.Dispose();
        }
        catch (Exception)
        {
            // 半途取消连接时释放临时 SshClient 的异常可安全忽略。
        }
    }

    private static AuthenticationMethod[] BuildAuthMethods(HostProfile profile)
    {
        var list = new List<AuthenticationMethod>();
        if (!string.IsNullOrWhiteSpace(profile.PrivateKeyPath) && File.Exists(profile.PrivateKeyPath))
        {
            var keyFile = string.IsNullOrEmpty(profile.Password)
                ? new PrivateKeyFile(profile.PrivateKeyPath)
                : new PrivateKeyFile(profile.PrivateKeyPath, profile.Password);
            list.Add(new PrivateKeyAuthenticationMethod(profile.Username, keyFile));
        }

        if (!string.IsNullOrEmpty(profile.Password))
        {
            list.Add(new PasswordAuthenticationMethod(profile.Username, profile.Password));
        }

        if (list.Count == 0)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.MissingSshCredentials));
        }

        return list.ToArray();
    }

    private void SetConnectingState(bool connecting)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            IsConnecting = connecting;
            UpdateTabTitle(null);
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsConnecting = connecting;
                UpdateTabTitle(null);
            });
        }
    }

    private void SetConnectedState(bool connected)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            IsConnected = connected;
            UpdateTabTitle(null);
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                IsConnected = connected;
                UpdateTabTitle(null);
            });
        }
    }

    private void UpdateTabTitle(string? remoteOscTitle)
    {
        Title = string.IsNullOrWhiteSpace(remoteOscTitle)
            ? Profile.Name
            : $"{Profile.Name} · {remoteOscTitle.Trim()}";
    }

    private void Log(string message, LogLevel level)
    {
        _logger?.Invoke(Profile.Name, message, level);
    }

    private void WriteWelcomeBanner()
    {
        var session = AppLangResources.Format(
            AppLangResourceKind.TerminalWelcomeSession, Profile.Name, Profile.EndpointSummary, SessionId);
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.TerminalColorsChanged -= ApplyColorScheme;
        ArcLanguage.Changed -= OnLanguageChanged;
        Disconnect();

        _closeTask = ReleaseCoreAfterIoAsync();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return new ValueTask(_closeTask);
    }

    private async Task ReleaseCoreAfterIoAsync()
    {
        // ConnectCoreAsync 已向调用方报告连接错误；这里只等待其 finally 释放临时连接。
        await Task.WhenAll(_connectTask, _readTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_coreLock)
        {
            _core.Dispose();
        }
    }

    private sealed class TerminalEffectsBridge(SshSessionService owner) : ITerminalEffects
    {
        public void WriteToPty(ReadOnlySpan<byte> reply)
        {
            var bytes = reply.ToArray();
            PostForCurrentStream(() => owner.WriteToStream(bytes));
        }
        public void Bell() { }
        public void TitleChanged(string title) => PostForCurrentStream(() => owner.UpdateTabTitle(title));
        public void WorkingDirectoryChanged(string raw) { }
        public ClipboardWriteResult ClipboardWrite(ClipboardTarget target, string mime, ReadOnlySpan<byte> data) =>
            default;
        public ClipboardReadDecision ClipboardRead(in PendingClipboardRead request) => default;
        public void Notification(string title, string body) =>
            PostForCurrentStream(() => owner.Log($"{title}: {body}", LogLevel.Info));
        public void Progress(ProgressState state, int? percent) { }
        public void SemanticPrompt(in SemanticPromptEvent e) { }
        public void RenderHold(bool hold) { }
        public void ResizeWindowRequested(int columns, int rows) { }
        public void FullReset() { }
        public void UnknownOsc(ReadOnlySpan<byte> payload, bool truncated) { }

        private void PostForCurrentStream(Action effect)
        {
            // 原生终端在 _core.Write 内同步回调。退出锁后执行，并丢弃旧连接排队的效果。
            if (owner._shellStream is not { } stream)
            {
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(owner._shellStream, stream))
                {
                    effect();
                }
            });
        }
    }
}
