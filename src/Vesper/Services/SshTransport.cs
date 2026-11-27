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

internal sealed class SshTransport(
    Func<Task> connectionEnded,
    Action<CancellationToken> resetTerminal,
    Action<long, ReadOnlySpan<byte>, CancellationToken> output,
    Action<long, SshTransportChange, Exception?> changed)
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
            stream = id == _connectionId ? _stream : null;
        }

        if (stream is not null)
        {
            stream.Write(data.ToArray(), 0, data.Length);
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
        using var stream = await client.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, ct);
        var buffer = new byte[128 * 1024];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        using var reader = new StreamReader(new MemoryStream(buffer, 0, count), Encoding.UTF8);
        return reader.ReadToEnd();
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
        if (!string.IsNullOrWhiteSpace(profile.PrivateKeyPath) && File.Exists(profile.PrivateKeyPath))
        {
            keyFile = string.IsNullOrEmpty(profile.Password)
                ? new PrivateKeyFile(profile.PrivateKeyPath)
                : new PrivateKeyFile(profile.PrivateKeyPath, profile.Password);
            methods.Add(new PrivateKeyAuthenticationMethod(profile.Username, keyFile));
        }

        if (!string.IsNullOrEmpty(profile.Password))
        {
            methods.Add(new PasswordAuthenticationMethod(profile.Username, profile.Password));
        }

        if (methods.Count == 0)
        {
            throw new MissingCredentialsException();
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
            var info = new ConnectionInfo(profile.Host, profile.Port, profile.Username, [.. methods])
            {
                Timeout = TimeSpan.FromSeconds(15),
            };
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
}
