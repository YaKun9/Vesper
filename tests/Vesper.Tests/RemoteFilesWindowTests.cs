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

    private static async Task WaitForIdleAsync(RemoteFilesViewModel files, CancellationToken ct)
    {
        while (files.IsBusy)
        {
            await Task.Delay(20, ct);
        }
    }
}
