using System.Buffers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.EdEC;
using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Utilities.IO.Pem;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;
using Renci.SshNet.Sftp;
using Vesper.Models;

namespace Vesper.Services;

internal enum SshTransportChange
{
    Connecting,
    Connected,
    Disconnected,
    Canceled,
    Failed,
    FilePreparationStarted,
    FilePreparationEnded,
    SftpUnavailable,
    SeenFailed,
    WriteFailed,
    SftpHostKeyRejected,
    TrustRevoked,
    ReadInterrupted,
    RetryScheduled,
    RetryExhausted,
    RetryStopped,
    ResizeFailed,
}

/// <summary>
/// SSH/SFTP 底层传输实现，独占全部 <c>Renci.SshNet</c> 连接与流资源（<see cref="SshClient"/>、<see cref="SftpClient"/>、
/// <see cref="ShellStream"/>、<see cref="PrivateKeyFile"/> 及认证方法）。
/// 本类严禁引用 <c>Avalonia.*</c>、<c>ObservableObject</c> 或任何 UI/本地化类型，状态与数据通过构造回调上抛给
/// <see cref="SshSessionService"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>锁序约束</b>：<c>_lifecycleLock</c> 仅保护连接状态切换与资源摘除，所有网络 I/O（握手、窗口缩放、流释放、等待读循环）
/// 一律在锁外执行。允许在 <c>_lifecycleLock</c> 内同步调用 <c>connectionEnded</c>（其内部会获取
/// <see cref="AgentExecution"/> 的执行锁）；严禁反向在执行锁或 <c>_coreLock</c> 内同步回调本类。
/// </para>
/// <para>
/// <b>连接代际与即时失效</b>：<c>_connectionId</c> 单调递增标识每次握手连接；<c>Write</c> 按传入 <c>id</c> 匹配当前活动流，
/// 换代即丢弃以防旧连接的 PTY 应答写入新连接；<c>DisconnectCore</c> 在锁内同步触发 <c>connectionEnded</c> 立即作废旧连接的
/// 执行状态与审批，不依赖异步 UI 通知。
/// </para>
/// <para>
/// <b>读缓冲同步消费与非阻塞关闭</b>：<c>ReadLoopAsync</c> 复用 8192 字节缓冲区，必须经 <c>output</c> 回调在读循环线程内
/// 同步消费，不得将切片排队给 UI 线程；<c>CloseAsync</c> 在锁内摘除连接并立即返回收尾任务（串联 <c>_connectTask</c> 与后台
/// <c>_drain</c>），避免在 UI 关页路径上同步阻塞等待网络退出。
/// </para>
/// </remarks>
internal sealed class SshTransport(KnownHostsStore hosts, Func<int> getKeepAliveSeconds, Func<HostKeyPrompt, CancellationToken, Task<HostKeyDecision>> decide, Func<bool, Task> connectionEnded, Action<CancellationToken> resetTerminal, Action<long, ReadOnlySpan<byte>, CancellationToken> output, Action<long, SshTransportChange, Exception?> changed, bool interactive)
{
    private readonly Lock _lifecycleLock = new();
    private long _connectionId;
    private bool _closed;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _readCts;
    private SshClient? _client;
    private SftpClient? _sftp;
    private SftpWorkspace? _files;
    private ShellStream? _stream;
    private SshReconnectPlan? _reconnect;
    private CancellationTokenSource? _retryDelay;
    private Task _retryTask = Task.CompletedTask;
    private Task _connectTask = Task.CompletedTask;
    private Task _readTask = Task.CompletedTask;
    private Task _writeTask = Task.CompletedTask;
    private Task _drain = Task.CompletedTask;
    private Task _retired = Task.CompletedTask;
    private TerminalWindow _window = new(0, 0, 0, 0);
    private TerminalInputQueue? _input;
    private bool _preparingFiles;
    private bool _interactive = interactive;
    private bool _trustRevoked;
    private HostKeyVerification? _verification;
    private KnownHostEntry? _lastTrust;
    private Task? _deferredFiles;

    internal (long Id, bool IsConnecting, bool IsConnected, int WaitingAttempt, bool PreparingFiles, bool AgentTrusted) State
    {
        get
        {
            lock (_lifecycleLock)
            {
                return (_connectionId, _client is null && _connectCts is { IsCancellationRequested: false }, _client is not null, _retryDelay is null ? 0 : _reconnect!.Attempt, _preparingFiles, !_trustRevoked);
            }
        }
    }

    // 只允许明确的网络故障。认证失败、密钥交换失败、指纹冲突、文件 I/O 及取消均到此为止。
    internal static bool IsNetworkFailure(Exception? error)
    {
        return error is SocketException or TimeoutException or SshOperationTimeoutException or SshConnectionException { DisconnectReason: DisconnectReason.ConnectionLost };
    }

    internal Task ConnectAsync(HostProfile profile, SemaphoreSlim? batch, CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            if (_closed || (_client is null && _connectCts is { IsCancellationRequested: false }))
            {
                return _connectTask;
            }

            StopReconnect();
            DisconnectCore();
            if (profile.AutoReconnect)
            {
                _reconnect = new SshReconnectPlan(profile, TimeProvider.System);
            }
            return StartConnection(profile, batch, ct);
        }
    }

    internal void ConfigureReconnect(HostProfile profile)
    {
        lock (_lifecycleLock)
        {
            if (!profile.AutoReconnect || profile.LegacyCredential.IsNotEmpty())
            {
                var cancelHandshake = _reconnect is { Attempt: > 0 } && _client is null && _connectCts is not null;
                StopReconnect();
                if (cancelHandshake)
                {
                    DisconnectCore();
                }
            }
            else if (_reconnect is not null)
            {
                _reconnect.Profile = profile;
            }
            else if (_client is not null || _connectCts is not null)
            {
                _reconnect = new SshReconnectPlan(profile, TimeProvider.System);
            }
        }
    }

    internal void Disconnect()
    {
        lock (_lifecycleLock)
        {
            StopReconnect();
            DisconnectCore();
        }
    }

    internal Task CloseAsync()
    {
        lock (_lifecycleLock)
        {
            _closed = true;
            StopReconnect();
            DisconnectCore();
            // 握手异常已通过 ConnectAsync 交付；关闭仍须等它的 finally 收完临时资源。
            return FinishCloseAsync(_connectTask, Task.WhenAll(_drain, _retryTask, _retired));
        }
    }

    internal Task AttachTerminalAsync(long id, HostProfile profile, CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_connectionId != id || _trustRevoked || _client is not { IsConnected: true } client || _stream is not null)
            {
                throw new NotConnectedException();
            }
            var size = _window;
            var opening = Task.Run(() => AttachTerminal(id, client, profile, size, ct), CancellationToken.None);
            _retired = FinishHandshakeAsync(opening, _retired);
            return opening;
        }
    }

    internal Task EnsureFilesAsync(long id, HostProfile profile, CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_connectionId != id || _trustRevoked || _client is null)
            {
                throw new NotConnectedException();
            }
            return StartDeferredFiles(id, profile).WaitAsync(ct);
        }
    }

    internal bool Write(long id, ReadOnlyMemory<byte> data)
    {
        lock (_lifecycleLock)
        {
            return id == _connectionId && _input is not null && _input.TryWrite(data);
        }
    }

    internal void Resize(int columns, int rows, int cellWidth, int cellHeight)
    {
        var size = new TerminalWindow((uint)columns, (uint)rows, (uint)(columns * cellWidth), (uint)(rows * cellHeight));
        lock (_lifecycleLock)
        {
            _window = size;
            _input?.Resize(size);
        }
    }

    internal async Task<(int ExitCode, string Output, string Error)> ExecuteRemoteCommandAsync(long id, string command, CancellationToken ct, Action? authorize = null)
    {
        SshClient client;
        lock (_lifecycleLock)
        {
            ct.ThrowIfCancellationRequested();
            client = id == _connectionId && !_trustRevoked && _client is { IsConnected: true } connected ? connected : throw new NotConnectedException();
        }

        // SSH.NET 的 ExecuteAsync 在返回 Task 前同步打开通道。两路输出必须在执行中就开始消费。
        return await Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(30);
            // 排队或创建命令期间调用方仍可撤销授权。提交前复核，网络等待不占用任何业务锁。
            authorize?.Invoke();
            var execution = cmd.ExecuteAsync(ct);
            // 已取消的 ExecuteAsync 会在打开通道之前直接返回，两条管道不会产生 EOF。
            if (execution.IsCanceled)
            {
                await execution;
            }
            using var stdout = new StreamReader(cmd.OutputStream, client.ConnectionInfo.Encoding);
            using var stderr = new StreamReader(cmd.ExtendedOutputStream, client.ConnectionInfo.Encoding);
            var output = stdout.ReadToEndAsync(ct);
            var error = stderr.ReadToEndAsync(ct);
            await Task.WhenAll(execution, output, error);
            return (cmd.ExitStatus ?? -1, await output, await error);
        }, ct).ConfigureAwait(false);
    }

    internal SftpWorkspace? OpenFiles()
    {
        lock (_lifecycleLock)
        {
            if (_sftp is not { IsConnected: true } client || _readCts is null)
            {
                return null;
            }
            return _files ??= new SftpWorkspace(new FileChannel(this, _connectionId), client.WorkingDirectory, client.ConnectionInfo.Host, client.ConnectionInfo.Port, _readCts.Token);
        }
    }

    internal async Task<string> ReadRemoteFileAsync(long id, string remotePath, CancellationToken ct)
    {
        SftpClient client;
        CancellationToken lifetime;
        lock (_lifecycleLock)
        {
            ct.ThrowIfCancellationRequested();
            if (id != _connectionId || _trustRevoked)
            {
                throw new NotConnectedException();
            }
            if (_preparingFiles)
            {
                throw new FilesPreparingException();
            }
            client = _sftp is { IsConnected: true } connected ? connected : throw new NotConnectedException();
            lifetime = _readCts!.Token;
        }

        // 主动断开时 SSH.NET 不一定唤醒已发出的 READ。只让读取任务跟随取得客户端时的连接。
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, ct);
        var token = cancellation.Token;
        const int Limit = 128 * 1024;
        var stream = await client.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, token).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(Limit);
        try
        {
            // 租到的数组可能更大，远端读取仍严格限定为 128 KiB，保留 BOM 检测。
            var count = await stream.ReadAtLeastAsync(buffer.AsMemory(0, Limit), Limit, throwOnEndOfStream: false, token).ConfigureAwait(false);
            using var reader = new StreamReader(new MemoryStream(buffer, 0, count, writable: false), Encoding.UTF8);
            return await reader.ReadToEndAsync(token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            await CloseReaderAsync(id, stream).ConfigureAwait(false);
        }
    }

    // SSH.NET 2026.0.1 在认证及子系统协商时同步等待。直接调用 Disconnect 会先置
    // _isDisconnecting，接收循环便不再唤醒等 VERSION、REALPATH 的线程，短握手反而等满 15 秒。
    // 只中止尚未移交的套接字，让接收循环照常通知等待者，客户端仍由握手任务释放。
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SocketDisconnectAndDispose")]
    private static extern void AbortSocket(Session session);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
    [return: UnsafeAccessorType("Renci.SshNet.ISession, Renci.SshNet")]
    private static extern object GetSession(BaseClient client);

    private static CancellationTokenRegistration AbortOnCancel(Session session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ct.Register(static state => AbortSocket((Session)state!), session);
    }

    private static ShellStream OpenShell(SshClient client, TerminalWindow size) => client.CreateShellStream("xterm-256color", size.Columns, size.Rows, size.Width, size.Height, 4096);

    private static async Task FinishHandshakeAsync(Task connect, Task drain)
    {
        await connect.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await drain.ConfigureAwait(false);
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

    private async ValueTask CloseReaderAsync(long id, SftpFileStream stream)
    {
        // SSH.NET 的 DisposeAsync 会在会话还开着时发送不可取消的 CLOSE。
        // 旧代已摘除时等客户端先关完，避免断线中途发出再也收不到应答的请求。
        Task closed;
        lock (_lifecycleLock)
        {
            closed = id == _connectionId && _sftp is not null ? Task.CompletedTask : _drain;
        }
        try
        {
            await closed.ConfigureAwait(false);
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task FinishCloseAsync(Task connect, Task drain)
    {
        await FinishHandshakeAsync(connect, drain).ConfigureAwait(false);
        // 取关页快照时，原代指纹回调可能仍在等生命周期锁。所有客户端退出后再等最后一次告警。
        Task final;
        lock (_lifecycleLock)
        {
            final = _drain;
        }
        await final.ConfigureAwait(false);
    }

    private void InvalidateAgentContext(bool sameTrust)
    {
        var invalidation = connectionEnded(sameTrust);
        if (!invalidation.IsCompletedSuccessfully)
        {
            _drain = Task.WhenAll(_drain, invalidation);
        }
    }

    // 锁内只摘下资源并登记收尾任务；不在调用线程等待网络关闭或读循环退出。
    private void DisconnectCore()
    {
        var active = _client is not null || _connectCts is { IsCancellationRequested: false };
        var cancelHandshake = _connectCts?.CancelAsync() ?? Task.CompletedTask;
        if (_connectCts is not null)
        {
            _connectCts = null;
            // 已取消的握手不再访问终端。SSH.NET 的同步 VERSION 等待在本地断开后仍可能等到操作超时。
            // 关页负责等它释放认证材料，但下一代只需等待旧终端 I/O 完成。
            _retired = FinishHandshakeAsync(_connectTask, _retired);
        }
        if (_verification is not null)
        {
            hosts.TrustRemoved -= OnTrustRemoved;
            _verification = null;
        }
        _deferredFiles = null;
        _preparingFiles = false;
        _input = null;
        var readCts = _readCts;
        if (readCts is not null)
        {
            var cancelRead = readCts.CancelAsync();
            var stream = _stream;
            var sftp = _sftp;
            var client = _client;
            var readTask = _readTask;
            var writeTask = _writeTask;
            var previous = _drain;
            _readCts = null;
            _stream = null;
            _sftp = null;
            _files = null;
            _client = null;
            _drain = Task.Run(async () =>
            {
                using (readCts)
                {
                    try
                    {
                        // 唯一读者由令牌唤醒，且可能正运行在 SSH.NET 接收线程上。
                        // 先让它退出，避免流释放持锁等 CLOSE，而接收线程又在等同一把锁。
                        await readTask;
                    }
                    finally
                    {
                        // 读任务的续接也可能仍在接收线程。Disconnect 会等待该线程结束，
                        // 切回线程池再关连接，解除写者对远端窗口的等待。
                        await Task.Yield();
                        DisposeTempResources(stream, sftp, client);
                        await Task.WhenAll(previous, cancelHandshake, cancelRead, writeTask);
                    }
                }
            });
        }
        else if (!cancelHandshake.IsCompletedSuccessfully)
        {
            _drain = Task.WhenAll(_drain, cancelHandshake);
        }

        // 同步撤销旧连接的执行权和审批。普通断线不改变主机信任，重连时还会核对信任版本。
        InvalidateAgentContext(sameTrust: !_trustRevoked && _lastTrust is not null);
        if (active)
        {
            changed(_connectionId, SshTransportChange.Disconnected, null);
        }
    }

    private Task StartConnection(HostProfile profile, SemaphoreSlim? batch, CancellationToken ct)
    {
        _trustRevoked = false;
        var id = ++_connectionId;
        var handshake = _connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = _drain;
        _connectTask = Task.Run(() => ConnectCoreAsync(id, profile, handshake, previous, batch), CancellationToken.None);
        changed(id, SshTransportChange.Connecting, null);
        return _connectTask;
    }

    // 下列重连状态转换与手工操作共用生命周期锁。延时只注册 Task.Delay，不执行网络回调。
    private void StopReconnect()
    {
        _reconnect = null;
        if (_retryDelay is { } delay)
        {
            _retryDelay = null;
            delay.Cancel();
            changed(_connectionId, SshTransportChange.RetryStopped, null);
        }
    }

    private void ScheduleReconnect()
    {
        if (_reconnect is not { } plan)
        {
            return;
        }
        if (!plan.TryAdvance())
        {
            _reconnect = null;
            changed(_connectionId, SshTransportChange.RetryExhausted, null);
            return;
        }
        _retryDelay = new CancellationTokenSource();
        _retryTask = RetryAsync(plan, _retryDelay);
        changed(_connectionId, SshTransportChange.RetryScheduled, null);
    }

    private async Task RetryAsync(SshReconnectPlan plan, CancellationTokenSource delay)
    {
        using (delay)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(SshReconnectPlan.DelaySeconds(plan.Attempt)), delay.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Task attempt;
            lock (_lifecycleLock)
            {
                if (_retryDelay != delay || _reconnect != plan)
                {
                    return;
                }
                _retryDelay = null;
                DisconnectCore();
                attempt = StartConnection(plan.Profile, null, CancellationToken.None);
            }

            // 原握手函数已上报错误。取消或拒绝信任也可能正常返回，须核对真实连接和计划身份。
            await attempt.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (_lifecycleLock)
            {
                if (_reconnect != plan || _connectTask != attempt || _client is not null || _retryDelay is not null)
                {
                    return;
                }
                if (IsNetworkFailure(attempt.Exception?.InnerException))
                {
                    ScheduleReconnect();
                }
                else
                {
                    _reconnect = null;
                    changed(_connectionId, SshTransportChange.RetryStopped, null);
                }
            }
        }
    }

    private async Task ConnectCoreAsync(long id, HostProfile profile, CancellationTokenSource handshake, Task previous, SemaphoreSlim? batch)
    {
        var ct = handshake.Token;
        SshClient? client = null;
        ShellStream? stream = null;
        HandshakeAttempt? attempt = null;
        try
        {
            await previous;
            ct.ThrowIfCancellationRequested();
            using var slot = new HandshakeSlot(batch, decide);
            await slot.EnterAsync(ct);
            var verification = new HostKeyVerification(hosts, slot.DecideAsync, id, hosts.Lookup(profile.Host, profile.Port));
            attempt = new HandshakeAttempt(this, id, verification, getKeepAliveSeconds());
            client = await attempt.OpenPrimaryAsync(profile, ct);
            ct.ThrowIfCancellationRequested();
            TerminalWindow size;
            var openTerminal = _interactive;
            lock (_lifecycleLock)
            {
                ct.ThrowIfCancellationRequested();
                size = _window;
                _verification = verification;
                hosts.TrustRemoved += OnTrustRemoved;
            }
            // 完成登录和登记撤销回调之间也可能刚好发生信任替换。
            verification.VerifyCurrent();
            if (openTerminal)
            {
                using (ct.Register(static state => ((SshClient)state!).Disconnect(), client))
                {
                    stream = OpenShell(client, size);
                }
                resetTerminal(ct);
            }
            slot.Release();
            var info = client.ConnectionInfo;
            lock (_lifecycleLock)
            {
                ct.ThrowIfCancellationRequested();
                attempt.ThrowIfPrimaryFailed();
                // 等待指纹确认期间可以发起离线回合。移交前使其与审批失效，不可继承本次登录。
                // 断线期间已退订指纹变更。即便重新信任同一把密钥，也不能跨信任版本续接。
                InvalidateAgentContext(sameTrust: _lastTrust is not null && verification.Used(_lastTrust));
                _lastTrust = verification.Trust;
                _reconnect?.Connected();
                _client = client;
                var readToken = (_readCts = new CancellationTokenSource()).Token;
                if (stream is not null)
                {
                    _preparingFiles = true;
                    StartTerminal(id, stream, size, readToken);
                }
                else
                {
                    _readTask = WatchConnectionAsync(id, client, readToken);
                }
                (client, stream) = (null, null);
                changed(id, SshTransportChange.Connected, null);
                _drain = Task.WhenAll(_drain, Task.Run(() => UpdateSeen(id, verification, readToken), CancellationToken.None));
            }

            if (openTerminal)
            {
                // 普通终端的文件握手沿用首次认证材料，AI 专用连接在首次读取时才创建文件通道。
                var files = PrepareFilesAsync(id, info, attempt, batch, ct);
                attempt = null;
                await files;
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested || ex is OperationCanceledException)
        {
            lock (_lifecycleLock)
            {
                if (_connectCts == handshake && _client is not null)
                {
                    DisconnectCore();
                }
            }
            changed(id, SshTransportChange.Canceled, ex);
        }
        catch (Exception ex)
        {
            changed(id, SshTransportChange.Failed, ex);
            throw;
        }
        finally
        {
            attempt?.Dispose();
            DisposeTempResources(stream, null, client);
            lock (_lifecycleLock)
            {
                if (_connectCts == handshake)
                {
                    if (_client is null && _verification is not null)
                    {
                        hosts.TrustRemoved -= OnTrustRemoved;
                        _verification = null;
                    }
                    _connectCts = null;
                }
                handshake.Dispose();
            }
        }
    }

    // 用户接管沿用已验证的客户端。创建 PTY 的同步网络操作不占用 UI 线程或生命周期锁。
    private void AttachTerminal(long id, SshClient client, HostProfile profile, TerminalWindow size, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stream = OpenShell(client, size);
        try
        {
            lock (_lifecycleLock)
            {
                ct.ThrowIfCancellationRequested();
                if (id != _connectionId || _client != client || _trustRevoked || !client.IsConnected)
                {
                    throw new NotConnectedException();
                }
                _interactive = true;
                StartTerminal(id, stream, size, _readCts!.Token);
                stream = null;
                _ = StartDeferredFiles(id, profile);
            }
        }
        finally
        {
            DisposeTempResources(stream, null, null);
        }
    }

    // 每代最多一份延迟握手。单个读者取消不取消其他读者，连接取消统一结束底层握手。
    private Task StartDeferredFiles(long id, HostProfile profile)
    {
        if (_sftp is not null)
        {
            return Task.CompletedTask;
        }
        if (_deferredFiles is { IsCompleted: false })
        {
            return _deferredFiles;
        }
        var token = _readCts!.Token;
        var verification = _verification!;
        _preparingFiles = true;
        changed(id, SshTransportChange.FilePreparationStarted, null);
        _deferredFiles = Task.Run(() => PrepareDeferredFilesAsync(id, profile, verification, token), CancellationToken.None);
        _retired = FinishHandshakeAsync(_deferredFiles, _retired);
        return _deferredFiles;
    }

    private async Task PrepareDeferredFilesAsync(long id, HostProfile profile, HostKeyVerification verification, CancellationToken ct)
    {
        HandshakeAttempt? attempt = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            verification.VerifyCurrent();
            attempt = new HandshakeAttempt(this, id, verification, getKeepAliveSeconds());
            var info = attempt.PrepareCredentials(profile);
            var files = PrepareFilesAsync(id, info, attempt, null, ct);
            attempt = null;
            await files;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_lifecycleLock)
            {
                if (id != _connectionId || _client is null)
                {
                    return;
                }
                _preparingFiles = false;
                if (ex is TrustConflictException)
                {
                    RevokeTrust();
                }
                else
                {
                    changed(id, SshTransportChange.SftpUnavailable, ex);
                }
            }
        }
        finally
        {
            attempt?.Dispose();
        }
    }

    private void OnTrustRemoved(KnownHostEntry previous)
    {
        lock (_lifecycleLock)
        {
            if (_verification?.Used(previous) == true)
            {
                RevokeTrust();
            }
        }
    }

    // 保留用户已经打开的终端，撤销所有引用该连接的 AI 权限。无终端的专用连接直接结束。
    private void RevokeTrust()
    {
        _trustRevoked = true;
        StopReconnect();
        if (_stream is null)
        {
            DisconnectCore();
        }
        else
        {
            InvalidateAgentContext(sameTrust: false);
        }
        changed(_connectionId, SshTransportChange.TrustRevoked, null);
    }

    private void StartTerminal(long id, ShellStream stream, TerminalWindow size, CancellationToken token)
    {
        _stream = stream;
        var input = _input = new TerminalInputQueue();
        if (size != _window)
        {
            input.Resize(_window);
        }
        var reading = Task.Run(() => ReadLoopAsync(id, stream, token), CancellationToken.None);
        _readTask = _readTask.IsCompleted ? reading : Task.WhenAll(_readTask, reading);
        _writeTask = Task.Run(() => WriteLoopAsync(id, stream, input, token), CancellationToken.None);
    }

    // 对端主动 SSH_MSG_DISCONNECT 不一定触发 ErrorOccurred。只查本地连接状态，不额外发包。
    private async Task WatchConnectionAsync(long id, SshClient client, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                lock (_lifecycleLock)
                {
                    if (id != _connectionId || _client != client || _stream is not null)
                    {
                        return;
                    }
                    if (!client.IsConnected)
                    {
                        DisconnectCore();
                        ScheduleReconnect();
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 主动断开、关页和换代已由 DisconnectCore 统一处理。
        }
    }

    private void UpdateSeen(long id, HostKeyVerification verification, CancellationToken ct)
    {
        try
        {
            verification.Connected(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 关闭或换代时停止等待写锁。
        }
        catch (Exception ex)
        {
            changed(id, SshTransportChange.SeenFailed, ex);
        }
    }

    private async Task PrepareFilesAsync(long id, ConnectionInfo info, HandshakeAttempt attempt, SemaphoreSlim? batch, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var started = false;
        try
        {
            if (batch is not null)
            {
                await batch.WaitAsync(deadline.Token);
            }
            try
            {
                var token = deadline.Token;
                Task setup;
                lock (_lifecycleLock)
                {
                    token.ThrowIfCancellationRequested();
                    setup = Task.Run(() => OpenFilesChannelAsync(id, info, attempt, token), CancellationToken.None);
                    // 在允许关页之前登记完整的网络任务。旧握手仅持有自己的客户端和认证材料。
                    _retired = Task.WhenAll(_retired, setup);
                    started = true;
                }
                await setup.WaitAsync(token);
            }
            finally
            {
                batch?.Release();
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            if (!attempt.SftpKeyRejected)
            {
                changed(id, SshTransportChange.SftpUnavailable, new TimeoutException());
            }
        }
        finally
        {
            if (!started)
            {
                attempt.Dispose();
            }
            lock (_lifecycleLock)
            {
                if (_connectionId == id && _client is not null)
                {
                    _preparingFiles = false;
                    changed(id, SshTransportChange.FilePreparationEnded, null);
                }
            }
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task OpenFilesChannelAsync(long id, ConnectionInfo info, HandshakeAttempt attempt, CancellationToken ct)
    {
        SftpClient? pending = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            pending = attempt.CreateSftp(info, ct);
            await pending.ConnectAsync(ct);

            lock (_lifecycleLock)
            {
                if (!ct.IsCancellationRequested && _connectionId == id && _client is not null && !attempt.SftpKeyRejected)
                {
                    _sftp = pending;
                    _preparingFiles = false;
                    pending = null;
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && !attempt.SftpKeyRejected)
            {
                changed(id, SshTransportChange.SftpUnavailable, ex);
            }
        }
        finally
        {
            DisposeTempResources(null, pending, null);
            attempt.Dispose();
        }
    }

    private async Task WriteLoopAsync(long id, ShellStream stream, TerminalInputQueue input, CancellationToken ct)
    {
        try
        {
            await input.RunAsync(data =>
            {
                stream.Write(data.Span);
                stream.Flush();
            }, size =>
            {
                try
                {
                    stream.ChangeWindowSize(size.Columns, size.Rows, size.Width, size.Height);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    changed(id, SshTransportChange.ResizeFailed, ex);
                }
            }, ct);
        }
        catch (Exception ex)
        {
            lock (_lifecycleLock)
            {
                if (!ct.IsCancellationRequested && _connectionId == id && _stream == stream)
                {
                    changed(id, SshTransportChange.WriteFailed, ex);
                    DisconnectCore();
                    if (IsNetworkFailure(ex))
                    {
                        ScheduleReconnect();
                    }
                }
            }
        }
    }

    private void InterruptActiveHost(long id, Exception error)
    {
        changed(id, SshTransportChange.ReadInterrupted, error);
        DisconnectCore();
        if (IsNetworkFailure(error))
        {
            ScheduleReconnect();
        }
    }

    // 指纹回调只登记一次后台日志任务。关页和重连的收尾都等待它，文件 I/O 不占用握手线程。
    private void ReportSftpHostKeyRejected(long id) => _drain = Task.WhenAll(_drain, Task.Run(() => changed(id, SshTransportChange.SftpHostKeyRejected, null)));

    // 调用方持有生命周期锁；异步释放可解除 SFTP 中正在等待的读操作。
    private void RetireUntrustedSftp(SftpClient client)
    {
        _drain = Task.WhenAll(_drain, Task.Run(() => DisposeTempResources(null, client, null)));
    }

    private async Task ReadLoopAsync(long id, ShellStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        // SSH.NET 的接收数组扩容后会保留到关页。允许等待中的唯一读者在数据到达时
        // 就地消费缓冲，避免在线程池调度期间将大段输出积压在 ShellStream 中。
        var signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { SingleReader = true, AllowSynchronousContinuations = true });
        void Wake(object? sender, EventArgs args) => signal.Writer.TryWrite(0);

        stream.Closed += Wake;
        // 服务端可直接发送 SSH_MSG_DISCONNECT 而不关闭 Channel。此时 SSH.NET 仅释放流，
        // 不发送 Closed。只检查本地释放标志，不发保活包，也不在空闲时占用工作线程。
        using var closedCheck = new Timer(_ =>
        {
            if (!stream.CanWrite)
            {
                signal.Writer.TryWrite(0);
            }
        }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        Exception? error = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var closed = !stream.CanWrite;
                if (!stream.DataAvailable)
                {
                    if (closed)
                    {
                        break;
                    }
                    // SSH.NET 只要存在 DataReceived 订阅者就会给事件再复制整包数据。
                    // 积压期间直接读缓存，仅在等待时订阅。订阅后重查以覆盖检查和订阅之间的到达。
                    stream.DataReceived += Wake;
                    try
                    {
                        if (stream.CanWrite && !stream.DataAvailable)
                        {
                            await signal.Reader.ReadAsync(ct);
                        }
                    }
                    finally
                    {
                        stream.DataReceived -= Wake;
                    }
                    continue;
                }
                var count = stream.Read(buffer, 0, buffer.Length);
                // 下一次读取会覆盖缓冲区；回调必须同步消费，不得把切片交给 UI 队列。
                output(id, buffer.AsSpan(0, count), ct);
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            stream.Closed -= Wake;
            lock (_lifecycleLock)
            {
                if (id == _connectionId && _stream is not null && !ct.IsCancellationRequested)
                {
                    if (error is not null)
                    {
                        InterruptActiveHost(id, error);
                    }
                    else
                    {
                        // 仅 shell 退出（如 exit）时 SSH 会话仍在线，不应替用户再次登录。
                        var lost = _client is { IsConnected: false };
                        DisconnectCore();
                        if (lost)
                        {
                            ScheduleReconnect();
                        }
                    }
                }
            }
        }
    }

    internal sealed class FilesPreparingException : InvalidOperationException;
    internal sealed class NotConnectedException : InvalidOperationException;
    internal sealed class MissingCredentialsException : InvalidOperationException;
    internal sealed class PrivateKeyFileNotFoundException(string path, IOException innerException) : FileNotFoundException(null, path, innerException);

    // 工作区仅持有这个按代际定位的通道。每个操作局部取得当时的客户端，
    // 断线、换代或 SFTP Rekey 被拒后都不能借用新连接继续旧任务。
    internal sealed class FileChannel(SshTransport owner, long id)
    {
        internal bool IsCurrent => TryClient() is not null;

        private SftpClient Client => TryClient() ?? throw new RemoteFileException(RemoteFileFailure.Disconnected);

        internal async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct)
        {
            var result = new List<RemoteEntry>();
            var prefix = path == "/" ? path : path + "/";
            // SSH.NET 用枚举令牌发 CLOSE，已取消的令牌会直接跳过关闭。按条目响应取消，
            // 让已发出的请求及 finally 中的关闭各自受客户端 OperationTimeout 约束。
            ct.ThrowIfCancellationRequested();
            await foreach (var file in Client.ListDirectoryAsync(path, CancellationToken.None))
            {
                ct.ThrowIfCancellationRequested();
                // 目录已在工作区入口校验。SSH.NET 的 Name 只保留最后一段，复用 FullName 前仍须核对直接子项关系。
                if (file.FullName.Length == prefix.Length + file.Name.Length && file.FullName.StartsWithOrdinal(prefix) && SftpWorkspace.IsSafeName(file.Name))
                {
                    result.Add(ToEntry(file, file.FullName));
                }
            }
            ct.ThrowIfCancellationRequested();
            result.Sort(static (left, right) =>
            {
                var order = right.IsDirectory.CompareTo(left.IsDirectory);
                return order == 0 ? string.CompareOrdinal(left.Name, right.Name) : order;
            });
            return result;
        }

        internal async Task<RemoteEntry> StatAsync(string path, CancellationToken ct)
        {
            var file = await Client.GetAsync(path, ct);
            // SSH.NET GetAsync 在 LSTAT 前先请求 REALPATH。解析后变成其他路径同样按链接拒绝。
            if (file.IsSymbolicLink || file.FullName != path)
            {
                throw new RemoteFileException(RemoteFileFailure.UnsupportedType);
            }
            return ToEntry(file, path);
        }

        internal async Task<bool> IsUploadDirectoryAsync(string directory, string destination, CancellationToken ct)
        {
            var file = await GetForUploadAsync(directory, destination, ct);
            return file.FullName == directory && file.IsDirectory && !file.IsSymbolicLink;
        }

        internal async Task<ReadOnlyMemory<byte>> ReadPrefixAsync(string path, Memory<byte> buffer, CancellationToken ct)
        {
            var input = await Client.OpenAsync(path, FileMode.Open, FileAccess.Read, ct);
            try
            {
                var count = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
                return buffer[..count];
            }
            finally
            {
                await owner.CloseReaderAsync(id, input);
            }
        }

        internal async Task DownloadAsync(RemoteEntry entry, Stream target, CancellationToken ct)
        {
            var input = await Client.OpenAsync(entry.Path, FileMode.Open, FileAccess.Read, ct);
            try
            {
                // 默认 CopyToAsync 会通过 Length 多发一次同步 FSTAT。显式给出缓冲大小，保留传输前后的文件核对。
                await input.CopyToAsync(target, 65536, ct);
                if (input.Position != entry.Size || await StatAsync(entry.Path, ct) != entry)
                {
                    throw new RemoteFileException(RemoteFileFailure.Changed);
                }
            }
            finally
            {
                await owner.CloseReaderAsync(id, input);
            }
        }

        internal async Task StageAsync(Stream source, string temporary, CancellationToken ct)
        {
            // SSH.NET 在排他 OPEN 和随后的 FSTAT 都完成后才交回流。中途取消会失去已创建
            // 文件的句柄。等本代客户端在操作期限内确认归属后再响应取消，打开失败时绝不按名称删除。
            ct.ThrowIfCancellationRequested();
            var output = await Client.OpenAsync(temporary, FileMode.CreateNew, FileAccess.Write, CancellationToken.None);
            try
            {
                await using (output)
                {
                    ct.ThrowIfCancellationRequested();
                    // 在写入首字节前限制临时文件权限，避免远端 umask 暴露未完成的内容。
                    await SetPermissionsAsync(temporary, 600, null, ct);
                    await source.CopyToAsync(output, ct);
                    await output.FlushAsync(ct);
                }
            }
            catch
            {
                await TryRemoveStageAsync(temporary);
                throw;
            }
        }

        internal async Task TryRemoveStageAsync(string temporary)
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var file = await Client.GetAsync(temporary, cleanup.Token);
                if (file.IsRegularFile && !file.IsSymbolicLink && file.FullName == temporary)
                {
                    await file.DeleteAsync(cleanup.Token);
                }
            }
            catch (Exception)
            {
                // 连接已断时保留原始异常，绝不能在重连后的主机上重试清理。
            }
        }

        internal void Replace(string temporary, string path) => Client.RenameFile(temporary, path, isPosix: true);

        internal async Task CommitUploadAsync(string temporary, string path, CancellationToken ct)
        {
            // 传输期间可能出现同名文件。提交前再次检查目标，最后使用不覆盖已有文件的标准 RENAME。
            var file = await GetForUploadAsync(temporary, path, ct);
            if (file.FullName != temporary || !file.IsRegularFile || file.IsSymbolicLink)
            {
                throw new RemoteFileException(RemoteFileFailure.Changed);
            }
            ct.ThrowIfCancellationRequested();
            // MoveTo 使用原始绝对目标路径，不像 RenameFile 会自动解析链接目标。
            file.MoveTo(path);
        }

        internal async Task SetPermissionsAsync(string path, short mode, RemoteEntry? original, CancellationToken ct)
        {
            var file = await Client.GetAsync(path, ct);
            // 三位权限输入不得静默清除 setuid、setgid 或 sticky 位。
            var unsupported = file.FullName != path || file.IsSymbolicLink || (!file.IsRegularFile && !file.IsDirectory);
            if (unsupported || file.Attributes.IsUIDBitSet || file.Attributes.IsGroupIDBitSet || file.Attributes.IsStickyBitSet)
            {
                throw new RemoteFileException(RemoteFileFailure.UnsupportedType);
            }
            // 手动操作比较用户确认的条目；替换时比较原文件。首次收紧临时文件权限时只允许普通文件。
            var changed = original is null ? !file.IsRegularFile : original.IsLink || file.IsRegularFile != original.IsFile || file.IsDirectory != original.IsDirectory || file.UserId != original.Owner || file.GroupId != original.Group;
            if (changed)
            {
                throw new RemoteFileException(RemoteFileFailure.Changed);
            }
            ct.ThrowIfCancellationRequested();
            file.SetPermissions(mode);
        }

        private static RemoteEntry ToEntry(ISftpFile file, string path)
        {
            static int Digit(bool read, bool write, bool execute) => (read ? 4 : 0) + (write ? 2 : 0) + (execute ? 1 : 0);
            var special = Digit(file.Attributes.IsUIDBitSet, file.Attributes.IsGroupIDBitSet, file.Attributes.IsStickyBitSet);
            var user = Digit(file.OwnerCanRead, file.OwnerCanWrite, file.OwnerCanExecute);
            var group = Digit(file.GroupCanRead, file.GroupCanWrite, file.GroupCanExecute);
            var others = Digit(file.OthersCanRead, file.OthersCanWrite, file.OthersCanExecute);
            var mode = special == 0 ? $"{user}{group}{others}" : $"{special}{user}{group}{others}";
            return new RemoteEntry(file.Name, path, mode, file.Length, file.LastWriteTimeUtc, file.IsDirectory, file.IsRegularFile, file.IsSymbolicLink)
            {
                Owner = file.UserId,
                Group = file.GroupId,
            };
        }

        private async Task<ISftpFile> GetForUploadAsync(string path, string destination, CancellationToken ct)
        {
            // 先后两次同名检查分别与目录和临时文件查询并行。两项都完成后才允许创建或提交。
            var client = Client;
            var source = client.GetAsync(path, ct);
            var exists = client.ExistsAsync(destination, ct);
            await Task.WhenAll(source, exists);
            if (await exists)
            {
                throw new RemoteFileException(RemoteFileFailure.AlreadyExists);
            }
            return await source;
        }

        private SftpClient? TryClient()
        {
            lock (owner._lifecycleLock)
            {
                return owner._connectionId == id && owner._sftp is { IsConnected: true } client ? client : null;
            }
        }
    }

    private sealed class FileClient(ConnectionInfo info, CancellationToken ct) : SftpClient(info)
    {
        protected override void OnConnected()
        {
            using var registration = AbortOnCancel((Session)GetSession(this), ct);
            base.OnConnected();
        }
    }

    // 认证材料只属于当前握手。客户端移交给活动连接后，本对象仅通过事件维持同钥校验。
    private sealed class HandshakeAttempt(SshTransport transport, long id, HostKeyVerification verification, int keepAliveSeconds) : IDisposable
    {
        private readonly TimeSpan _interval = keepAliveSeconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(keepAliveSeconds);
        private AuthenticationMethod[] _methods = [];
        private PrivateKeyFile? _keyFile;
        private byte[]? _password;
        private volatile Exception? _primaryFailure;
        private SshClient? _verifiedPrimary;
        private volatile bool _sftpKeyRejected;
        private CancellationToken _authToken;

        internal bool SftpKeyRejected => _sftpKeyRejected;

        public void Dispose() => ReleaseAuthentication();

        internal async Task<SshClient> OpenPrimaryAsync(HostProfile profile, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                _authToken = ct;
                var info = PrepareCredentials(profile);
                var client = new SshClient(info) { KeepAliveInterval = _interval };
                client.HostKeyReceived += OnPrimaryKey;
                try
                {
                    await client.ConnectAsync(ct);
                    return client;
                }
                catch
                {
                    DisposeTempResources(null, null, client);
                    ct.ThrowIfCancellationRequested();
                    ThrowIfPrimaryFailed();
                    if (verification.Prompt is null)
                    {
                        throw;
                    }
                }
                ReleaseAuthentication();
                await verification.ConfirmAsync(ct);
            }
        }

        internal void ThrowIfPrimaryFailed()
        {
            if (_primaryFailure is { } failure)
            {
                ExceptionDispatchInfo.Throw(failure);
            }
        }

        internal FileClient CreateSftp(ConnectionInfo info, CancellationToken ct)
        {
            _authToken = ct;
            var client = new FileClient(info, ct) { KeepAliveInterval = _interval, OperationTimeout = TimeSpan.FromSeconds(15) };
            client.HostKeyReceived += OnSftpKey;
            return client;
        }

        internal ConnectionInfo PrepareCredentials(HostProfile profile)
        {
            var methods = new List<AuthenticationMethod>(2);
            if (profile.PrivateKeyPath.HasValue())
            {
                using var stream = OpenPrivateKeyFile(profile.PrivateKeyPath);
                // 私钥口令仅用于本地解锁私钥文件，绝不作为远端密码发送。
                _keyFile = ReadPrivateKey(stream, profile.PrivateKeyPassphrase);
                methods.Add(new KeyLogin(this, profile.Username, _keyFile));
            }

            if (profile.Password.IsNotEmpty())
            {
                _password = Encoding.UTF8.GetBytes(profile.Password);
                methods.Add(new PasswordLogin(this, profile.Username, _password));
            }

            if (methods.Count == 0)
            {
                throw new MissingCredentialsException();
            }
            _methods = [.. methods];
            return new ConnectionInfo(profile.Host, profile.Port, profile.Username, _methods) { Timeout = TimeSpan.FromSeconds(15) };
        }

        private static PrivateKeyFile ReadPrivateKey(FileStream stream, string passphrase)
        {
            using var reader = new StreamReader(stream, leaveOpen: true);
            var header = reader.ReadLine();
            stream.Position = 0;
            if (header is not ("-----BEGIN PRIVATE KEY-----" or "-----BEGIN ENCRYPTED PRIVATE KEY-----"))
            {
                return new PrivateKeyFile(stream, passphrase.IsEmpty() ? null : passphrase);
            }

            // RFC 8410 §7 的 Ed25519 种子还有一层 OCTET STRING。SSH.NET 2026.0.1
            // 将外层内容直接交给 ED25519Key，长度头被当作种子前两字节，生成了错误的公钥。
            reader.DiscardBufferedData();
            var pem = new PemReader(reader).ReadPemObject();
            var password = passphrase.ToCharArray();
            try
            {
                var info = pem.Type == "ENCRYPTED PRIVATE KEY" ? PrivateKeyInfoFactory.CreatePrivateKeyInfo(password, EncryptedPrivateKeyInfo.GetInstance(pem.Content)) : PrivateKeyInfo.GetInstance(pem.Content);
                if (info.PrivateKeyAlgorithm.Algorithm.Equals(EdECObjectIdentifiers.id_Ed25519))
                {
                    var seed = Asn1OctetString.GetInstance(info.ParsePrivateKey()).GetOctets();
                    try
                    {
                        if (seed.Length != 32)
                        {
                            throw new CryptographicException();
                        }
                        return new PrivateKeyFile(new ED25519Key(seed));
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(seed);
                    }
                }

                // RSA/ECDSA 的签名算法协商仍由 SSH.NET 完成。传入已解密的 PKCS#8，避免再次派生口令密钥。
                var der = info.GetDerEncoded();
                var decoded = PemEncoding.WriteUtf8("PRIVATE KEY"u8, der);
                try
                {
                    using var input = new MemoryStream(decoded, writable: false);
                    return new PrivateKeyFile(input);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(der);
                    CryptographicOperations.ZeroMemory(decoded);
                }
            }
            finally
            {
                Array.Clear(password);
                CryptographicOperations.ZeroMemory(pem.Content);
            }
        }

        private static FileStream OpenPrivateKeyFile(string path)
        {
            if (path.StartsWithOrdinal("~/"))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
                path = Path.Join(home, path.AsSpan(2));
            }

            try
            {
                return File.OpenRead(path);
            }
            catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new PrivateKeyFileNotFoundException(path, ex);
            }
        }

        private void ReleaseAuthentication()
        {
            foreach (var method in _methods)
            {
                method.Dispose();
            }
            _authToken = default;
            // ConnectionInfo 持有传入的数组，两个客户端会一直引用它。认证结束后清除同一份引用。
            Array.Clear(_methods);
            _methods = [];
            if (_password is not null)
            {
                CryptographicOperations.ZeroMemory(_password);
                _password = null;
            }
            if (_keyFile?.Key is ED25519Key key)
            {
                // SSH.NET 2026.0.1 复制了种子，Dispose 本身不清零。
                CryptographicOperations.ZeroMemory(key.PrivateKey);
            }
            _keyFile?.Dispose();
            _keyFile = null;
        }

        private void OnPrimaryKey(object? sender, HostKeyEventArgs e)
        {
            e.CanTrust = verification.Accept(e.HostKey, e.HostKeyName);
            if (e.CanTrust)
            {
                if (_verifiedPrimary is null)
                {
                    // 只有通过第一次主机验证的客户端才可能发生 Rekey。首次 TOFU 拒绝仍交给确认流程。
                    _verifiedPrimary = (SshClient)sender!;
                    _verifiedPrimary.ErrorOccurred += OnPrimaryError;
                }
            }
            else if (verification.Prompt is null)
            {
                FailPrimary(sender, new HostKeyChangedException());
            }
        }

        private void OnPrimaryError(object? sender, ExceptionEventArgs e)
        {
            // SSH.NET 的接收循环报告错误后结束，是否自动重连另由 IsNetworkFailure 判定。
            if (ReferenceEquals(sender, _verifiedPrimary))
            {
                FailPrimary(sender, e.Exception);
            }
        }

        private void FailPrimary(object? sender, Exception error)
        {
            // 公钥拒绝与 SSH.NET 的错误事件可能属于同一次交换；首个错误决定本代连接的结局。
            lock (transport._lifecycleLock)
            {
                if (_primaryFailure is not null || id != transport._connectionId)
                {
                    return;
                }
                _primaryFailure = error;
                if (transport._client is not null && ReferenceEquals(transport._client, sender))
                {
                    transport.InterruptActiveHost(id, error);
                }
            }
        }

        private void OnSftpKey(object? sender, HostKeyEventArgs e)
        {
            e.CanTrust = verification.Matches(e.HostKey);
            if (e.CanTrust)
            {
                return;
            }
            lock (transport._lifecycleLock)
            {
                if (_sftpKeyRejected)
                {
                    return;
                }
                _sftpKeyRejected = true;
                transport.ReportSftpHostKeyRejected(id);
                if (id == transport._connectionId && transport._client is not null)
                {
                    transport.RevokeTrust();
                }
                if (id == transport._connectionId && transport._sftp is { } active && ReferenceEquals(sender, active))
                {
                    transport._sftp = null;
                    transport._files = null;
                    transport.RetireUntrustedSftp(active);
                }
            }
        }

        // 认证方法由主连接和同代文件连接依次使用。仅在各自同步认证期间监听该段的取消。
        private sealed class KeyLogin(HandshakeAttempt owner, string user, PrivateKeyFile key) : PrivateKeyAuthenticationMethod(user, key)
        {
            public override AuthenticationResult Authenticate(Session session)
            {
                using var registration = AbortOnCancel(session, owner._authToken);
                return base.Authenticate(session);
            }
        }

        private sealed class PasswordLogin(HandshakeAttempt owner, string user, byte[] password) : PasswordAuthenticationMethod(user, password)
        {
            public override AuthenticationResult Authenticate(Session session)
            {
                using var registration = AbortOnCancel(session, owner._authToken);
                return base.Authenticate(session);
            }
        }
    }
}
