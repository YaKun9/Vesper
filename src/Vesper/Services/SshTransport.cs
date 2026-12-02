using System.Text;
using Renci.SshNet;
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
    ReadInterrupted,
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
internal sealed class SshTransport(Func<Task> connectionEnded, Action<CancellationToken> resetTerminal, Action<long, ReadOnlySpan<byte>, CancellationToken> output, Action<long, SshTransportChange, Exception?> changed)
{
    private readonly Lock _lifecycleLock = new();
    private long _connectionId;
    private bool _closed;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _readCts;
    private SshClient? _client;
    private SftpClient? _sftp;
    private ShellStream? _stream;
    private Task _connectTask = Task.CompletedTask;
    private Task _readTask = Task.CompletedTask;
    private Task _drain = Task.CompletedTask;
    private (uint Columns, uint Rows, uint Width, uint Height) _window;

    internal (long Id, bool IsConnecting, bool IsConnected) State
    {
        get
        {
            lock (_lifecycleLock)
            {
                return (_connectionId, _stream is null && _connectCts is { IsCancellationRequested: false }, _stream is not null);
            }
        }
    }

    internal Task ConnectAsync(HostProfile profile, CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            if (_closed || !_connectTask.IsCompleted)
            {
                return _connectTask;
            }

            DisconnectCore();
            var id = ++_connectionId;
            var handshake = _connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var previous = _drain;
            _connectTask = Task.Run(() => ConnectCoreAsync(id, profile, handshake, previous), CancellationToken.None);
            changed(id, SshTransportChange.Connecting, null);
            return _connectTask;
        }
    }

    internal void Disconnect()
    {
        lock (_lifecycleLock)
        {
            DisconnectCore();
        }
    }

    internal Task CloseAsync()
    {
        lock (_lifecycleLock)
        {
            _closed = true;
            DisconnectCore();
            // 握手异常已通过 ConnectAsync 交付；关闭仍须等它的 finally 收完临时资源。
            return FinishCloseAsync(_connectTask, _drain);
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
            _readCts = null;
            _stream = null;
            _sftp = null;
            _client = null;
            _drain = Task.Run(async () =>
            {
                try
                {
                    // 先关闭流以解除挂起的读取，再等读循环退出并回收取消源。
                    DisposeTempResources(stream, sftp, client);
                    await Task.WhenAll(cancelHandshake, cancelRead, readTask);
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

    private async Task ConnectCoreAsync(long id, HostProfile profile, CancellationTokenSource handshake, Task previous)
    {
        var ct = handshake.Token;
        SshClient? client = null;
        SftpClient? sftp = null;
        ShellStream? stream = null;
        var methods = new List<AuthenticationMethod>();
        PrivateKeyFile? keyFile = null;
        try
        {
            await previous;
            ct.ThrowIfCancellationRequested();
            BuildAuthMethods(profile, methods, out keyFile);
            var info = new ConnectionInfo(profile.Host, profile.Port, profile.Username, [.. methods]) { Timeout = TimeSpan.FromSeconds(15) };
            client = new SshClient(info);
            await client.ConnectAsync(ct);
            ct.ThrowIfCancellationRequested();
            (uint Columns, uint Rows, uint Width, uint Height) size;
            lock (_lifecycleLock)
            {
                size = _window;
            }
            stream = client.CreateShellStream("xterm-256color", size.Columns, size.Rows, size.Width, size.Height, 4096);
            try
            {
                sftp = new SftpClient(info);
                await sftp.ConnectAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // SFTP 不可用时仍保留已建立的 SSH 终端；取消不走这条降级路径。
                DisposeTempResources(null, sftp, null);
                sftp = null;
                changed(id, SshTransportChange.SftpUnavailable, ex);
            }

            ct.ThrowIfCancellationRequested();
            resetTerminal(ct);
            while (true)
            {
                lock (_lifecycleLock)
                {
                    ct.ThrowIfCancellationRequested();
                    if (size == _window)
                    {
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
            changed(id, SshTransportChange.Canceled, null);
        }
        catch (Exception ex)
        {
            changed(id, SshTransportChange.Failed, ex);
            throw;
        }
        finally
        {
            DisposeTempResources(stream, sftp, client);
            foreach (var method in methods)
            {
                method.Dispose();
            }
            keyFile?.Dispose();
            lock (_lifecycleLock)
            {
                _connectCts = null;
                handshake.Dispose();
            }
        }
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
                        changed(id, SshTransportChange.ReadInterrupted, error);
                    }
                    DisconnectCore();
                }
            }
        }
    }

    internal sealed class NotConnectedException : InvalidOperationException;
    internal sealed class MissingCredentialsException : InvalidOperationException;
    internal sealed class PrivateKeyFileNotFoundException(string path, IOException innerException) : FileNotFoundException(null, path, innerException);
}
