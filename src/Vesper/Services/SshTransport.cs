using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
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
    SftpUnavailable,
    SftpHostKeyRejected,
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
/// <see cref="SshSessionService"/> 的 <c>_agentLock</c>）；严禁反向在 <c>_agentLock</c> 或 <c>_coreLock</c> 内同步回调本类。
/// </para>
/// <para>
/// <b>连接代际与即时失效</b>：<c>_connectionId</c> 单调递增标识每次握手连接；<c>Write</c> 按传入 <c>id</c> 匹配当前活动流，
/// 换代即丢弃以防旧连接的 PTY 应答写入新连接；<c>DisconnectCore</c> 在锁内同步触发 <c>connectionEnded</c> 立即作废旧 AI
/// 上下文与审批，不依赖异步 UI 通知。
/// </para>
/// <para>
/// <b>读缓冲同步消费与非阻塞关闭</b>：<c>ReadLoopAsync</c> 复用 8192 字节缓冲区，必须经 <c>output</c> 回调在读循环线程内
/// 同步消费，不得将切片排队给 UI 线程；<c>CloseAsync</c> 在锁内摘除连接并立即返回收尾任务（串联 <c>_connectTask</c> 与后台
/// <c>_drain</c>），避免在 UI 关页路径上同步阻塞等待网络退出。
/// </para>
/// </remarks>
internal sealed class SshTransport(KnownHostsStore hosts, Func<HostKeyPrompt, CancellationToken, Task<HostKeyDecision>> decide, Func<Task> connectionEnded, Action<CancellationToken> resetTerminal, Action<long, ReadOnlySpan<byte>, CancellationToken> output, Action<long, SshTransportChange, Exception?> changed)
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
    private Task _drain = Task.CompletedTask;
    private (uint Columns, uint Rows, uint Width, uint Height) _window;

    internal (long Id, bool IsConnecting, bool IsConnected, int WaitingAttempt) State
    {
        get
        {
            lock (_lifecycleLock)
            {
                return (_connectionId, _stream is null && _connectCts is { IsCancellationRequested: false }, _stream is not null, _retryDelay is null ? 0 : _reconnect!.Attempt);
            }
        }
    }

    // 只允许明确的网络故障。认证失败、密钥交换失败、指纹冲突、文件 I/O 及取消均到此为止。
    internal static bool IsNetworkFailure(Exception? error) => error is SocketException or TimeoutException or SshOperationTimeoutException
        or SshConnectionException { DisconnectReason: DisconnectReason.ConnectionLost };

    internal Task ConnectAsync(HostProfile profile, int keepAliveSeconds, CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            if (_closed || !_connectTask.IsCompleted)
            {
                return _connectTask;
            }

            StopReconnect();
            DisconnectCore();
            if (profile.AutoReconnect)
            {
                _reconnect = new SshReconnectPlan(profile, keepAliveSeconds, TimeProvider.System);
            }
            return StartConnection(profile, keepAliveSeconds, ct);
        }
    }

    internal void ConfigureReconnect(HostProfile profile, int keepAliveSeconds)
    {
        lock (_lifecycleLock)
        {
            if (!profile.AutoReconnect || profile.LegacyCredential.IsNotEmpty())
            {
                var cancelHandshake = _reconnect is { Attempt: > 0 } && _stream is null && _connectCts is not null;
                StopReconnect();
                if (cancelHandshake)
                {
                    DisconnectCore();
                }
            }
            else if (_reconnect is not null)
            {
                _reconnect.Update(profile, keepAliveSeconds);
            }
            else if (_stream is not null || _connectCts is not null)
            {
                _reconnect = new SshReconnectPlan(profile, keepAliveSeconds, TimeProvider.System);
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
            return FinishCloseAsync(_connectTask, Task.WhenAll(_drain, _retryTask));
        }
    }

    internal void Write(long id, ReadOnlySpan<byte> data)
    {
        ShellStream? stream;
        lock (_lifecycleLock)
        {
            // 输入或 PTY 应答可能在重连前产生，只能写入原连接的流。
            stream = id == _connectionId ? _stream : null;
        }

        if (stream is not null)
        {
            stream.Write([.. data], 0, data.Length);
            stream.Flush();
        }
    }

    internal void Resize(int columns, int rows, int cellWidth, int cellHeight)
    {
        var size = (Columns: (uint)columns, Rows: (uint)rows, Width: (uint)(columns * cellWidth), Height: (uint)(rows * cellHeight));
        ShellStream? stream;
        lock (_lifecycleLock)
        {
            _window = size;
            stream = _stream;
        }
        stream?.ChangeWindowSize(size.Columns, size.Rows, size.Width, size.Height);
    }

    internal async Task<(int ExitCode, string Output, string Error)> ExecuteRemoteCommandAsync(string command, CancellationToken ct)
    {
        SshClient client;
        lock (_lifecycleLock)
        {
            client = _client is { IsConnected: true } connected ? connected : throw new NotConnectedException();
        }
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(30);
        await cmd.ExecuteAsync(ct);
        return (cmd.ExitStatus ?? -1, cmd.Result ?? string.Empty, cmd.Error ?? string.Empty);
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

    internal async Task<string> ReadRemoteFileAsync(string remotePath, CancellationToken ct)
    {
        SftpClient client;
        lock (_lifecycleLock)
        {
            client = _sftp is { IsConnected: true } connected ? connected : throw new NotConnectedException();
        }

        await using var stream = await client.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, ct);
        // 先限制从远端读取的字节数，再由 StreamReader 识别 BOM 并解码。
        var buffer = new byte[128 * 1024];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        using var reader = new StreamReader(new MemoryStream(buffer, 0, count), Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }

    private static async Task FinishCloseAsync(Task connect, Task drain)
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

    // 锁内只摘下资源并登记收尾任务；不在调用线程等待网络关闭或读循环退出。
    private void DisconnectCore()
    {
        var active = _stream is not null || _connectCts is { IsCancellationRequested: false };
        var cancelHandshake = _connectCts?.CancelAsync() ?? Task.CompletedTask;
        var readCts = _readCts;
        if (readCts is not null)
        {
            var cancelRead = readCts.CancelAsync();
            var stream = _stream;
            var sftp = _sftp;
            var client = _client;
            var readTask = _readTask;
            var previous = _drain;
            _readCts = null;
            _stream = null;
            _sftp = null;
            _files = null;
            _client = null;
            _drain = Task.Run(async () =>
            {
                try
                {
                    // 先关闭流以解除挂起的读取，再等读循环退出并回收取消源。
                    DisposeTempResources(stream, sftp, client);
                    await Task.WhenAll(previous, cancelHandshake, cancelRead, readTask);
                }
                finally
                {
                    readCts.Dispose();
                }
            });
        }
        else if (!cancelHandshake.IsCompletedSuccessfully)
        {
            _drain = Task.WhenAll(_drain, cancelHandshake);
        }

        // 锁内同步作废旧 AI 上下文和审批，取消回调由后台收尾任务等待。
        var invalidation = connectionEnded();
        if (!invalidation.IsCompletedSuccessfully)
        {
            _drain = Task.WhenAll(_drain, invalidation);
        }
        if (active)
        {
            changed(_connectionId, SshTransportChange.Disconnected, null);
        }
    }

    private Task StartConnection(HostProfile profile, int keepAliveSeconds, CancellationToken ct)
    {
        var id = ++_connectionId;
        var handshake = _connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previous = _drain;
        _connectTask = Task.Run(() => ConnectCoreAsync(id, profile, keepAliveSeconds, handshake, previous), CancellationToken.None);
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
        _retryTask = RetryAsync(plan, _retryDelay, _connectTask);
        changed(_connectionId, SshTransportChange.RetryScheduled, null);
    }

    private async Task RetryAsync(SshReconnectPlan plan, CancellationTokenSource delay, Task previous)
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
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            Task attempt;
            lock (_lifecycleLock)
            {
                if (_retryDelay != delay || _reconnect != plan)
                {
                    return;
                }
                _retryDelay = null;
                DisconnectCore();
                attempt = StartConnection(plan.Profile, plan.KeepAliveSeconds, CancellationToken.None);
            }

            // 原握手函数已上报错误。取消或拒绝信任也可能正常返回，须核对真实连接和计划身份。
            await attempt.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (_lifecycleLock)
            {
                if (_reconnect != plan || _stream is not null || _retryDelay is not null)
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

    private async Task ConnectCoreAsync(long id, HostProfile profile, int keepAliveSeconds, CancellationTokenSource handshake, Task previous)
    {
        var ct = handshake.Token;
        SshClient? client = null;
        SftpClient? sftp = null;
        ShellStream? stream = null;
        try
        {
            await previous;
            ct.ThrowIfCancellationRequested();
            var verification = new HostKeyVerification(hosts, decide, id, hosts.Lookup(profile.Host, profile.Port));
            using var attempt = new HandshakeAttempt(this, id, verification, keepAliveSeconds);
            client = await attempt.OpenPrimaryAsync(profile, ct);
            ct.ThrowIfCancellationRequested();
            (uint Columns, uint Rows, uint Width, uint Height) size;
            lock (_lifecycleLock)
            {
                size = _window;
            }
            stream = client.CreateShellStream("xterm-256color", size.Columns, size.Rows, size.Width, size.Height, 4096);
            try
            {
                sftp = attempt.CreateSftp(client.ConnectionInfo);
                await sftp.ConnectAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // SFTP 不可用时仍保留已建立的 SSH 终端；取消不走这条降级路径。
                DisposeTempResources(null, sftp, null);
                sftp = null;
                if (!attempt.SftpKeyRejected)
                {
                    changed(id, SshTransportChange.SftpUnavailable, ex);
                }
            }

            ct.ThrowIfCancellationRequested();
            resetTerminal(ct);
            while (true)
            {
                lock (_lifecycleLock)
                {
                    ct.ThrowIfCancellationRequested();
                    attempt.ThrowIfPrimaryFailed();
                    if (attempt.SftpKeyRejected && sftp is not null)
                    {
                        RetireUntrustedSftp(sftp);
                        sftp = null;
                    }
                    if (size == _window)
                    {
                        _reconnect?.Connected();
                        _client = client;
                        _sftp = sftp;
                        _stream = stream;
                        var readStream = stream;
                        var readToken = (_readCts = new CancellationTokenSource()).Token;
                        // 所有权已移交给活动连接；握手的 finally 不再释放这些资源。
                        (client, sftp, stream) = (null, null, null);
                        _readTask = Task.Run(() => ReadLoopAsync(id, readStream, readToken), CancellationToken.None);
                        changed(id, SshTransportChange.Connected, null);
                        break;
                    }
                    size = _window;
                }

                // SFTP 握手期间窗口可能已变；网络调用不占用生命周期锁。
                try
                {
                    stream.ChangeWindowSize(size.Columns, size.Rows, size.Width, size.Height);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    changed(id, SshTransportChange.ResizeFailed, ex);
                }
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested || ex is OperationCanceledException)
        {
            changed(id, SshTransportChange.Canceled, ex);
        }
        catch (Exception ex)
        {
            changed(id, SshTransportChange.Failed, ex);
            throw;
        }
        finally
        {
            DisposeTempResources(stream, sftp, client);
            lock (_lifecycleLock)
            {
                _connectCts = null;
                handshake.Dispose();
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
        Exception? error = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(), ct);
                if (count == 0)
                {
                    break;
                }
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
            await foreach (var file in Client.ListDirectoryAsync(path, ct))
            {
                if (SftpWorkspace.IsSafeName(file.Name))
                {
                    result.Add(ToEntry(file, SftpWorkspace.Join(path, file.Name)));
                }
            }
            return [.. result.OrderByDescending(item => item.IsDirectory).ThenBy(item => item.Name, StringComparer.Ordinal)];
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

        internal Task<bool> ExistsAsync(string path, CancellationToken ct) => Client.ExistsAsync(path, ct);

        internal async Task<byte[]> ReadPrefixAsync(string path, int limit, CancellationToken ct)
        {
            await using var input = await Client.OpenAsync(path, FileMode.Open, FileAccess.Read, ct);
            var bytes = new byte[limit];
            var count = await input.ReadAtLeastAsync(bytes, limit, throwOnEndOfStream: false, ct);
            return count == limit ? bytes : bytes[..count];
        }

        internal async Task DownloadAsync(RemoteEntry entry, Stream target, CancellationToken ct)
        {
            await using var input = await Client.OpenAsync(entry.Path, FileMode.Open, FileAccess.Read, ct);
            await input.CopyToAsync(target, ct);
            if (input.Position != entry.Size || await StatAsync(entry.Path, ct) != entry)
            {
                throw new RemoteFileException(RemoteFileFailure.Changed);
            }
        }

        internal async Task StageAsync(Stream source, string temporary, CancellationToken ct)
        {
            var output = await Client.OpenAsync(temporary, FileMode.CreateNew, FileAccess.Write, ct);
            try
            {
                await using (output)
                {
                    // 在写入首字节前限制临时文件权限，避免远端 umask 暴露未完成的内容。
                    SetPermissions(temporary, 600);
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

        internal void Commit(string temporary, string path, bool replace)
        {
            if (replace)
            {
                Client.RenameFile(temporary, path, isPosix: true);
            }
            else
            {
                // MoveTo 使用原始绝对目标路径，不像 RenameFile 会自动解析链接目标。
                var file = Client.Get(temporary);
                if (file.FullName != temporary || !file.IsRegularFile || file.IsSymbolicLink)
                {
                    throw new RemoteFileException(RemoteFileFailure.Changed);
                }
                file.MoveTo(path);
            }
        }

        internal void SetPermissions(string path, short mode)
        {
            var file = Client.Get(path);
            // 三位权限输入不得静默清除 setuid、setgid 或 sticky 位。
            if (file.FullName != path || file.IsSymbolicLink || (!file.IsRegularFile && !file.IsDirectory)
                || file.Attributes.IsUIDBitSet || file.Attributes.IsGroupIDBitSet || file.Attributes.IsStickyBitSet)
            {
                throw new RemoteFileException(RemoteFileFailure.UnsupportedType);
            }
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

        private SftpClient? TryClient()
        {
            lock (owner._lifecycleLock)
            {
                return owner._connectionId == id && owner._sftp is { IsConnected: true } client ? client : null;
            }
        }
    }

    // 认证材料只属于当前握手。客户端移交给活动连接后，本对象仅通过事件维持同钥校验。
    private sealed class HandshakeAttempt(SshTransport transport, long id, HostKeyVerification verification, int keepAliveSeconds) : IDisposable
    {
        private readonly TimeSpan _interval = keepAliveSeconds == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(keepAliveSeconds);
        private readonly List<AuthenticationMethod> _methods = [];
        private PrivateKeyFile? _keyFile;
        private volatile Exception? _primaryFailure;
        private SshClient? _verifiedPrimary;
        private volatile bool _sftpKeyRejected;

        internal bool SftpKeyRejected => _sftpKeyRejected;

        public void Dispose() => ReleaseAuthentication();

        internal async Task<SshClient> OpenPrimaryAsync(HostProfile profile, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                BuildAuthMethods(profile, _methods, out _keyFile);
                var info = new ConnectionInfo(profile.Host, profile.Port, profile.Username, [.. _methods]) { Timeout = TimeSpan.FromSeconds(15) };
                var client = new SshClient(info) { KeepAliveInterval = _interval };
                client.HostKeyReceived += OnPrimaryKey;
                try
                {
                    await client.ConnectAsync(ct);
                    verification.Connected(ct);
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

        internal SftpClient CreateSftp(ConnectionInfo info)
        {
            var client = new SftpClient(info) { KeepAliveInterval = _interval };
            client.HostKeyReceived += OnSftpKey;
            return client;
        }

        private static void BuildAuthMethods(HostProfile profile, List<AuthenticationMethod> methods, out PrivateKeyFile? keyFile)
        {
            keyFile = null;
            if (profile.PrivateKeyPath.HasValue())
            {
                using var stream = OpenPrivateKeyFile(profile.PrivateKeyPath);
                // 私钥口令仅用于本地解锁私钥文件，绝不作为远端密码发送。
                keyFile = profile.PrivateKeyPassphrase.IsEmpty() ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, profile.PrivateKeyPassphrase);
                methods.Add(new PrivateKeyAuthenticationMethod(profile.Username, keyFile));
            }

            if (profile.Password.IsNotEmpty())
            {
                methods.Add(new PasswordAuthenticationMethod(profile.Username, profile.Password));
            }

            if (methods.Count == 0)
            {
                throw new MissingCredentialsException();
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
            _methods.Clear();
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
            if (ReferenceEquals(sender, _verifiedPrimary) &&
                (e.Exception is SshConnectionException { DisconnectReason: DisconnectReason.KeyExchangeFailed } || IsNetworkFailure(e.Exception)))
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
                if (id == transport._connectionId && transport._sftp is { } active && ReferenceEquals(sender, active))
                {
                    transport._sftp = null;
                    transport._files = null;
                    transport.RetireUntrustedSftp(active);
                }
            }
        }
    }

}
