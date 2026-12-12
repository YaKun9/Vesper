using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.Tests;

internal sealed class LoopbackHost : IAsyncDisposable
{
    private readonly Process _process;
    private readonly DirectoryInfo _directory;
    private string _fingerprint = string.Empty;

    private LoopbackHost()
    {
        _directory = Directory.CreateTempSubdirectory("vesper-loopback-");
        Root = _directory.CreateSubdirectory("files");
        var executable = Environment.GetEnvironmentVariable("VESPER_TEST_PYTHON") ?? (OperatingSystem.IsWindows() ? "python" : "python3");
        _process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                ArgumentList = { Path.Join(AppContext.BaseDirectory, "loopback_host.py") },
                WorkingDirectory = _directory.FullName,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
    }

    internal DirectoryInfo Root { get; }
    internal HostProfile Profile { get; } = new() { Name = "fixture", Host = "127.0.0.1", Username = "local", Password = "unused" };
    internal AiSettings Ai { get; } = new() { Model = "local", ApiKey = "unused" };
    internal string Input => Read("pty.bin");
    internal string Commands => Read("exec.txt");
    internal string LogRequest => Read("log-request.json");

    public async ValueTask DisposeAsync()
    {
        try
        {
            // 关闭标准输入通知回环服务退出，超时才强制终止。等子进程释放文件后再删除临时目录。
            _process.StandardInput.Close();
            try
            {
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (TimeoutException)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
        }
        finally
        {
            _process.Dispose();
            _directory.Delete(true);
        }
    }

    internal static async Task<LoopbackHost> StartAsync()
    {
        var server = new LoopbackHost();
        try
        {
            server._process.Start();
        }
        catch
        {
            server._process.Dispose();
            server._directory.Delete(true);
            throw;
        }

        try
        {
            var line = await server._process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) ?? throw new InvalidOperationException("Check tests/requirements.txt. " + await server._process.StandardError.ReadToEndAsync());
            var fields = line.Split(' ');
            server.Profile.Port = int.Parse(fields[0], CultureInfo.InvariantCulture);
            server.Ai.Endpoint = $"http://127.0.0.1:{fields[1]}/v1";
            server._fingerprint = fields[2];
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    internal async Task ConnectAsync(SshSessionService session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        session.HostKeyConfirmation.PropertyChanged += Respond;
        try
        {
            await session.ConnectAsync(timeout.Token);
        }
        finally
        {
            session.HostKeyConfirmation.PropertyChanged -= Respond;
        }

        void Respond(object? sender, PropertyChangedEventArgs e)
        {
            if (session.HostKeyConfirmation.Request is { } request)
            {
                Assert.Equal(_fingerprint, request.Fingerprint);
                request.TrustCommand.Execute(null);
            }
        }
    }

    internal async Task DropConnectionsAsync()
    {
        await _process.StandardInput.WriteLineAsync("drop");
        Assert.Equal("dropped", await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private string Read(string file)
    {
        var path = Path.Join(_directory.FullName, file);
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }
}
