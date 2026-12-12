using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Vesper.Localization;
using Vesper.Services;
using Vesper.ViewModels;
using Vesper.Views;

namespace Vesper.Tests;

public sealed class RemoteFilesWindowTests
{
    [AvaloniaFact]
    public async Task BrowserKeepsSelectionAndEditsBoundToTheOriginalConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var remote = Path.Join(host.Root.FullName, "记录.log");
        await File.WriteAllTextAsync(remote, "sample\n", ct);
        var workspace = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        var files = new RemoteFilesViewModel(session, workspace, main);
        var window = new RemoteFilesWindow { DataContext = files };
        try
        {
            window.Show();
            await WaitForIdleAsync(files, ct);
            var list = Assert.Single(window.GetVisualDescendants().OfType<ListBox>());
            Assert.Single(list.Items);
            list.SelectedIndex = 0;
            Assert.True(files.CanRead);
            Assert.Equal("/记录.log", files.Selected?.Path);
            var open = window.GetVisualDescendants().OfType<TKCode.Arc.Button>().Single(button => Equals(button.Content, AppLangResources.Get(AppLangResourceKind.FilesOpen)));
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForIdleAsync(files, ct);
            Assert.True(files.IsEditing, files.Status);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TKCode.Arc.Textarea>());
            Assert.Equal("sample\n", editor.Text);
            window.UpdateLayout();
            Assert.True(editor.Bounds.Height > 100, editor.Bounds.ToString());
            editor.Text = "edited\n";
            Assert.True(files.IsDirty);
            await files.SaveAsync();
            Assert.False(files.IsDirty, files.Status);
            Assert.Equal("edited\n", await File.ReadAllTextAsync(remote, ct));
            await files.ExitEditorAsync();
            Assert.False(files.IsEditing);

            session.Disconnect();
            await host.ConnectAsync(session);
            await files.RefreshAsync();
            Assert.True(files.IsExpired);
            Assert.False(files.HasCurrentAddress);
            Assert.False(files.IsBoundTo(Assert.IsType<SftpWorkspace>(session.OpenFiles())));
        }
        finally
        {
            if (files.IsEditing)
            {
                await files.ExitEditorAsync();
            }
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DroppedFilesUploadIntoTheDisplayedDirectoryWithoutReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var files = new RemoteFilesViewModel(session, Assert.IsType<SftpWorkspace>(session.OpenFiles()), main);
        var window = new RemoteFilesWindow { DataContext = files };
        var local = Directory.CreateTempSubdirectory("vesper-upload-");
        try
        {
            var directory = host.Root.CreateSubdirectory("data");
            window.Show();
            await WaitForIdleAsync(files, ct);
            files.Selected = Assert.Single(files.Entries);
            await files.OpenAsync();
            Assert.Equal("/data", files.Address);

            using var transfer = new DataTransfer();
            foreach (var name in new[] { "a.txt", "b.txt" })
            {
                var path = Path.Join(local.FullName, name);
                await File.WriteAllTextAsync(path, name, ct);
                var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
                Assert.NotNull(file);
                transfer.Add(DataTransferItem.CreateFile(file));
            }
            var target = window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "DropTarget");
            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, target, default, KeyModifiers.None);
            target.RaiseEvent(drop);
            Assert.Equal(DragDropEffects.Copy, drop.DragEffects);
            await WaitForIdleAsync(files, ct);
            Assert.False(files.HasError, files.Status);
            Assert.Equal(2, files.Entries.Count);
            var destination = Path.Join(directory.FullName, "a.txt");
            Assert.Equal("a.txt", await File.ReadAllTextAsync(destination, ct));
            Assert.Equal("b.txt", await File.ReadAllTextAsync(Path.Join(directory.FullName, "b.txt"), ct));
            var changed = Path.Join(local.FullName, "a.txt");
            await File.WriteAllTextAsync(changed, "replacement", ct);
            await files.UploadAsync([changed]);
            Assert.True(files.HasError);
            Assert.Equal("a.txt", await File.ReadAllTextAsync(destination, ct));
        }
        finally
        {
            window.Close();
            local.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task DownloadsNeverOverwriteLocalFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var remote = Path.Join(host.Root.FullName, "data");
        var destination = Path.Join(host.Root.FullName, "copy");
        await File.WriteAllTextAsync(remote, "new", ct);
        var files = new RemoteFilesViewModel(session, Assert.IsType<SftpWorkspace>(session.OpenFiles()), main);
        await files.RefreshAsync();
        var entry = Assert.Single(files.Entries);
        await files.DownloadAsync(entry, destination);
        Assert.False(files.HasError, files.Status);
        Assert.Equal("new", await File.ReadAllTextAsync(destination, ct));
        await File.WriteAllTextAsync(destination, "retained", ct);
        await files.DownloadAsync(entry, destination);
        Assert.True(files.HasError);
        Assert.Equal("retained", await File.ReadAllTextAsync(destination, ct));
        Assert.Equal(2, host.Root.GetFiles().Length);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingDownloadOnlyRemovesItsOwnTemporaryFile(bool close)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        var folder = host.Root.Parent!.FullName;
        var local = Directory.CreateDirectory(Path.Join(folder, "local"));
        var target = Path.Join(local.FullName, "file");
        await File.WriteAllBytesAsync(Path.Join(host.Root.FullName, "file"), new byte[65536], ct);
        var files = new RemoteFilesViewModel(session, Assert.IsType<SftpWorkspace>(session.OpenFiles()), main);
        await files.RefreshAsync();
        var gate = Path.Join(folder, "hold-read");
        await File.WriteAllTextAsync(gate, string.Empty, ct);
        var transfer = files.DownloadAsync(Assert.Single(files.Entries), target);
        string temporary;
        try
        {
            while (!File.Exists(Path.Join(folder, "reading")))
            {
                await Task.Delay(5, ct);
            }
            temporary = Assert.Single(local.GetFiles(".vesper-*.tmp")).FullName;
            if (close)
            {
                files.Close();
                // 退出时 UI 不再处理回调。Unix 可在流关闭前复用旧名称，后续清理不能误删它。
                if (!OperatingSystem.IsWindows())
                {
                    Assert.False(File.Exists(temporary));
                    File.WriteAllText(temporary, "retained");
                }
            }
            else
            {
                // 本地文件在下载期间才出现，提交时仍须拒绝覆盖。
                File.WriteAllText(target, "retained");
            }
        }
        finally
        {
            File.Delete(gate);
            await transfer.WaitAsync(ct);
        }

        if (close)
        {
            Assert.False(File.Exists(target));
            if (OperatingSystem.IsWindows())
            {
                Assert.Empty(local.GetFiles());
            }
            else
            {
                Assert.Equal("retained", File.ReadAllText(temporary));
            }
        }
        else
        {
            Assert.True(files.HasError);
            Assert.Equal("retained", File.ReadAllText(target));
            Assert.False(File.Exists(temporary));
        }
    }

    [AvaloniaFact]
    public async Task LongDirectoryRecyclesRowsAndRefreshesOnlyAfterSaving()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var main = new MainViewModel(manager, new OpsAgentService(manager));
        var session = manager.CreateSession(host.Profile);
        await host.ConnectAsync(session);
        for (var i = 0; i < 256; i++)
        {
            await File.WriteAllTextAsync(Path.Join(host.Root.FullName, $"{i:D3}"), "open", ct);
        }
        var files = new RemoteFilesViewModel(session, Assert.IsType<SftpWorkspace>(session.OpenFiles()), main);
        var window = new RemoteFilesWindow { DataContext = files };
        try
        {
            window.Show();
            await WaitForIdleAsync(files, ct);
            var list = Assert.Single(window.GetVisualDescendants().OfType<ListBox>());
            window.UpdateLayout();
            Assert.InRange(list.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 100);
            list.SelectedIndex = 255;
            list.ScrollIntoView(255);
            window.UpdateLayout();
            Assert.Equal("/255", files.Selected?.Path);
            var entries = files.Entries;
            await files.OpenAsync();
            Assert.True(files.IsEditing);
            await files.ExitEditorAsync();
            Assert.Same(entries, files.Entries);
            await files.OpenAsync();
            files.Text = "discard";
            await files.ExitEditorAsync();
            Assert.Same(entries, files.Entries);

            await files.OpenAsync();
            files.Text = "saved";
            await files.SaveAsync();
            Assert.False(files.HasError);
            files.Text = "discard after save";
            await files.ExitEditorAsync();
            Assert.NotSame(entries, files.Entries);
            Assert.Equal(5, files.Selected?.Size);
            Assert.Equal("saved", await File.ReadAllTextAsync(Path.Join(host.Root.FullName, "255"), ct));

            await File.WriteAllTextAsync(Path.Join(host.Root.FullName, "255"), "external", ct);
            await files.RefreshAsync();
            Assert.Equal(8, files.Selected?.Size);
        }
        finally
        {
            if (files.IsEditing)
            {
                await files.ExitEditorAsync();
            }
            window.Close();
        }
    }

    private static async Task WaitForIdleAsync(RemoteFilesViewModel files, CancellationToken ct)
    {
        while (files.IsBusy)
        {
            await Task.Delay(20, ct);
        }
    }
}
