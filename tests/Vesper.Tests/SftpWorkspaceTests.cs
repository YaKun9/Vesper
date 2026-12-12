using System.Text;
using Vesper.Services;

namespace Vesper.Tests;

public sealed class SftpWorkspaceTests
{
    [Fact]
    public void PathsAreAbsolutePosixAndChildNamesNeverTraverse()
    {
        Assert.Equal("/data/日志.log", SftpWorkspace.Join("/data/", "日志.log"));
        Assert.Equal("/data", SftpWorkspace.Parent("/data/a/"));
        Assert.Equal("/", SftpWorkspace.Parent("/"));
        foreach (var name in new[] { "", ".", "..", "/other", "../file", "x\0y", "x\ny" })
        {
            Assert.Equal(RemoteFileFailure.InvalidPath, Assert.Throws<RemoteFileException>(() => SftpWorkspace.Join("/data", name)).Failure);
        }
        Assert.Throws<RemoteFileException>(() => SftpWorkspace.Join("data", "file"));
    }

    [AvaloniaFact]
    public async Task UploadDownloadModesAndDuplicateProtection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        Assert.Null(session.OpenFiles());
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        Assert.Equal("/", files.Home);
        var folder = host.Root.CreateSubdirectory("日志");
        var dir = Assert.Single(await files.ListAsync(files.Home, ct));
        Assert.True(dir.IsDirectory);
        Assert.Equal("/日志", dir.Path);

        var bytes = new byte[300_123];
        Random.Shared.NextBytes(bytes);
        var path = SftpWorkspace.Join(dir.Path, "data file.bin");
        using var source = new MemoryStream(bytes);
        await files.UploadAsync(source, path, ct);
        await FailsAsync(RemoteFileFailure.AlreadyExists, () => files.UploadAsync(Stream.Null, path, ct));
        var entry = Assert.Single(await files.ListAsync(dir.Path, ct));
        Assert.True(entry.IsFile);
        Assert.Equal(bytes.Length, entry.Size);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Join(folder.FullName, entry.Name), ct));

        using var target = new MemoryStream();
        await files.DownloadAsync(path, target, ct);
        Assert.Equal(bytes, target.ToArray());
        await FailsAsync(RemoteFileFailure.InvalidPermissions, () => files.SetPermissionsAsync(entry, "789", ct));
        if (!OperatingSystem.IsWindows())
        {
            await files.SetPermissionsAsync(entry, "640", ct);
            Assert.Equal("640", Assert.Single(await files.ListAsync(dir.Path, ct)).Permissions);
            var local = Path.Join(folder.FullName, entry.Name);
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            Assert.Equal(mode, File.GetUnixFileMode(local));
            File.SetUnixFileMode(local, mode | UnixFileMode.StickyBit);
            await FailsAsync(RemoteFileFailure.UnsupportedType, () => files.SetPermissionsAsync(entry, "600", ct));
            Assert.Equal(mode | UnixFileMode.StickyBit, File.GetUnixFileMode(local));
        }
    }

    [AvaloniaFact]
    public async Task PermissionChangesCheckTheSelectedTypeAndOwnership()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var path = Path.Join(host.Root.FullName, "item");
        await File.WriteAllTextAsync(path, "data", ct);
        var entry = Assert.Single(await files.ListAsync("/", ct));
        await FailsAsync(RemoteFileFailure.Changed, () => files.SetPermissionsAsync(entry with { Owner = entry.Owner + 1 }, "700", ct));
        await FailsAsync(RemoteFileFailure.Changed, () => files.SetPermissionsAsync(entry with { Group = entry.Group + 1 }, "700", ct));
        File.Delete(path);
        Directory.CreateDirectory(path);
        await FailsAsync(RemoteFileFailure.Changed, () => files.SetPermissionsAsync(entry, "700", ct));
        var directory = Assert.Single(await files.ListAsync("/", ct));
        if (!OperatingSystem.IsWindows())
        {
            await files.SetPermissionsAsync(directory, "700", ct);
            Assert.Equal("700", Assert.Single(await files.ListAsync("/", ct)).Permissions);
        }
        Directory.Delete(path);
        await File.WriteAllTextAsync(path, "new", ct);
        await FailsAsync(RemoteFileFailure.Changed, () => files.SetPermissionsAsync(directory, "700", ct));
    }

    [AvaloniaFact]
    public async Task CancellationWhileAwaitingCreateRemovesTheConfirmedStage()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var gate = Path.Join(host.Root.Parent!.FullName, "hold-create");
        await File.WriteAllTextAsync(gate, string.Empty, deadline.Token);
        using var input = new MemoryStream("sample"u8.ToArray());
        var transfer = files.UploadAsync(input, "/target", stop.Token);
        try
        {
            while (host.Root.GetFiles(".vesper-*.tmp").Length == 0)
            {
                await Task.Delay(5, deadline.Token);
            }
            await stop.CancelAsync();
        }
        finally
        {
            File.Delete(gate);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.WaitAsync(deadline.Token));
        Assert.Empty(host.Root.GetFiles());
    }

    [AvaloniaFact]
    public async Task EditingPreservesBomAndRejectsLostUpdates()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var local = Path.Join(host.Root.FullName, "text");
        await File.WriteAllTextAsync(local, "before\r\n", Encoding.UTF8, ct);
        var snapshot = await files.OpenTextAsync("/text", ct);
        Assert.Equal("before\r\n", snapshot.Text);
        var saved = await files.SaveTextAsync(snapshot, "修改\n", ct);
        Assert.Equal("修改\n", saved.Text);
        Assert.Equal(Encoding.UTF8.GetBytes("\uFEFF修改\n"), await File.ReadAllBytesAsync(local, ct));

        var modified = File.GetLastWriteTimeUtc(local);
        await File.WriteAllTextAsync(local, "其他\n", Encoding.UTF8, ct);
        File.SetLastWriteTimeUtc(local, modified);
        await FailsAsync(RemoteFileFailure.Changed, () => files.SaveTextAsync(saved, "lost", ct));
        Assert.Equal("其他\n", await File.ReadAllTextAsync(local, ct));
        Assert.Single(host.Root.GetFiles());
    }

    [AvaloniaFact]
    public async Task ConcurrentEditorsOnlyCommitOneVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var first = new SshSessionService(host.Profile);
        await using var second = new SshSessionService(host.Profile);
        await host.ConnectAsync(first);
        await host.ConnectAsync(second);
        var a = Assert.IsType<SftpWorkspace>(first.OpenFiles());
        var b = Assert.IsType<SftpWorkspace>(second.OpenFiles());
        var path = Path.Join(host.Root.FullName, "shared");
        await File.WriteAllTextAsync(path, "base", ct);
        var originalA = await a.OpenTextAsync("/shared", ct);
        var originalB = await b.OpenTextAsync("/shared", ct);
        var writes = new[] { a.SaveTextAsync(originalA, "left", ct), b.SaveTextAsync(originalB, "right", ct) };
        await FailsAsync(RemoteFileFailure.Changed, () => Task.WhenAll(writes));
        var winner = Assert.Single(writes, task => task.IsCompletedSuccessfully);
        Assert.Equal((await winner).Text, await File.ReadAllTextAsync(path, ct));
        Assert.Single(host.Root.GetFiles());
    }

    [AvaloniaFact]
    public async Task RejectsBinaryAndOversizedEditsAndBoundsLogReads()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var path = Path.Join(host.Root.FullName, "file");
        await File.WriteAllBytesAsync(path, [0xff, 0xfe], ct);
        await FailsAsync(RemoteFileFailure.NotText, () => files.OpenTextAsync("/file", ct));
        await File.WriteAllBytesAsync(path, [0, 1, 2], ct);
        await FailsAsync(RemoteFileFailure.NotText, () => files.ReadLogAsync("/file", ct));
        var prefix = new string('a', (128 * 1024) - 1);
        await File.WriteAllTextAsync(path, prefix + "限" + new string('b', 1024 * 1024), ct);
        await FailsAsync(RemoteFileFailure.TooLarge, () => files.OpenTextAsync("/file", ct));
        Assert.Equal(prefix, await files.ReadLogAsync("/file", ct));
        await FailsAsync(RemoteFileFailure.UnsupportedType, () => files.OpenTextAsync("/", ct));
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Join(host.Root.FullName, "link"), "file");
            await FailsAsync(RemoteFileFailure.UnsupportedType, () => files.ReadLogAsync("/link", ct));
        }
    }

    [AvaloniaFact]
    public async Task CancelledTransferLeavesNoFileAndOldWindowCannotUseNewConnection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        Assert.True(files.BelongsTo(session));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var pending = new InterruptedUpload(cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.UploadAsync(pending, "/incomplete", cancelled.Token));
        Assert.Empty(host.Root.GetFiles());
        session.Disconnect();
        await host.ConnectAsync(session);
        Assert.False(files.BelongsTo(session));
        Assert.True(Assert.IsType<SftpWorkspace>(session.OpenFiles()).IsCurrent);
        await FailsAsync(RemoteFileFailure.Disconnected, () => files.UploadAsync(Stream.Null, "/wrong", ct));
        Assert.Empty(host.Root.GetFiles());
    }

    [AvaloniaFact]
    public async Task EmptyTextAndExactUtf8LimitRoundTripWithoutPadding()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var path = Path.Join(host.Root.FullName, "limit");
        await File.WriteAllTextAsync(path, string.Empty, ct);
        Assert.Empty((await files.OpenTextAsync("/limit", ct)).Text);
        var text = new string('x', (1024 * 1024) - 6) + "界";
        await File.WriteAllTextAsync(path, text, Encoding.UTF8, ct);
        var snapshot = await files.OpenTextAsync("/limit", ct);
        Assert.True(snapshot.HasBom);
        Assert.Equal(text, snapshot.Text);
        await FailsAsync(RemoteFileFailure.TooLarge, () => files.SaveTextAsync(snapshot, text + "x", ct));
        var saved = await files.SaveTextAsync(snapshot, string.Empty, ct);
        Assert.True(saved.HasBom);
        Assert.Empty(saved.Text);
        Assert.Equal(Encoding.UTF8.GetPreamble(), await File.ReadAllBytesAsync(path, ct));
    }

    [AvaloniaFact]
    public async Task UploadNeverReplacesAFileCreatedDuringTransfer()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        using var source = new RacingUpload(host.Root);
        await FailsAsync(RemoteFileFailure.AlreadyExists, () => files.UploadAsync(source, "/target", ct));
        var only = Assert.Single(host.Root.GetFiles());
        Assert.Equal("target", only.Name);
        Assert.Equal("retained", await File.ReadAllTextAsync(only.FullName, ct));
    }

    private static async Task FailsAsync(RemoteFileFailure expected, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<RemoteFileException>(action);
        Assert.Equal(expected, error.Failure);
    }

    private sealed class RacingUpload(DirectoryInfo directory) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            if (!OperatingSystem.IsWindows())
            {
                var stage = Assert.Single(directory.GetFiles(".vesper-*.tmp"));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(stage.FullName));
            }
            await destination.WriteAsync("upload"u8.ToArray(), cancellationToken);
            await File.WriteAllTextAsync(Path.Join(directory.FullName, "target"), "retained", cancellationToken);
        }
    }

    private sealed class InterruptedUpload(CancellationTokenSource cancellation) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("partial"u8.ToArray(), cancellationToken);
            await cancellation.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
