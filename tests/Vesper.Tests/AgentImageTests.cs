using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using SkiaSharp;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class AgentImageTests
{
    [Fact]
    public void NormalizationAppliesExifOrientationAndRemovesSourceMetadata()
    {
        var jpeg = Encode(SKEncodedImageFormat.Jpeg);
        // EXIF Orientation = 6，显示时需要顺时针转 90°。
        byte[] oriented = [0xFF, 0xD8, 0xFF, 0xE1, 0, 34, .. "Exif"u8, 0, 0, .. "II"u8, 42, 0, 8, 0, 0, 0, 1, 0, 18, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0, .. jpeg.AsSpan(2)];
        using var stream = new MemoryStream(oriented);
        var result = AgentImageDecoder.Decode(stream, ".JPEG", TestContext.Current.CancellationToken);
        Assert.Equal("image/jpeg", result.MediaType);
        Assert.Equal(-1, result.Bytes.AsSpan().IndexOf("Exif"u8));
        using var pixels = SKBitmap.Decode(result.Bytes);
        Assert.Equal(24, pixels.Width);
        Assert.Equal(40, pixels.Height);
        Assert.True(pixels.GetPixel(10, 5).Red > 240);
        Assert.True(pixels.GetPixel(10, 35).Blue > 240);
    }

    [AvaloniaFact]
    public async Task MixedPasteFreezesOnlyFilesInOrderAndPreservesHistoryWhenRetryIsRemoved()
    {
        var window = new Window();
        using var draft = new AgentImageDraft();
        var directory = Directory.CreateTempSubdirectory("vesper-images-");
        try
        {
            window.Show();
            var clipboard = window.Clipboard!;
            var ct = TestContext.Current.CancellationToken;
            var path = Path.Join(directory.FullName, "original.png");
            var transfer = new DataTransfer();
            foreach (var name in new[] { "original.png", "wrong.jpg", "second.webp" })
            {
                var file = Path.Join(directory.FullName, name);
                var bytes = Encode(name == "second.webp" ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Png);
                await File.WriteAllBytesAsync(file, bytes, ct);
                var item = DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(file))!);
                item.Set(DataFormat.Text, path);
                item.Set(DataFormat.Bitmap, () => throw new InvalidOperationException("Duplicate bitmap read."));
                transfer.Add(item);
            }
            var missing = new DataTransferItem();
            missing.Set(DataFormat.File, static () => null);
            transfer.Add(missing);
            await clipboard.SetDataAsync(transfer);
            Assert.Null(await draft.ImportClipboardAsync(clipboard)!);
            Assert.NotEmpty(draft.Notice);
            Assert.False(draft.CanSend);
            Assert.Equal(4, draft.Items.Count);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.ImageUnreadable), draft.Items[3].Error);
            draft.Remove(draft.Items[3]);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.ImageUnsupported), draft.Items[1].Error);
            draft.Remove(draft.Items[1]);
            Assert.True(draft.CanSend);
            Assert.Equal(["image/png", "image/webp"], draft.Items.Select(item => item.MediaType));
            await File.WriteAllTextAsync(path, "changed", ct);

            var history = draft.Take();
            Assert.False(draft.HasItems);
            draft.Restore(history);
            draft.Remove(draft.Items[0]);
            Assert.Same(history[1], Assert.Single(draft.Items));
            draft.Discard();
            draft.Restore(history);
            Assert.True(history[0].Data.Equals(draft.Items[0].Data));
            draft.Clear();
            await clipboard.SetTextAsync(path);
            Assert.Null(draft.ImportClipboardAsync(clipboard));
            Assert.False(draft.HasItems);
        }
        finally
        {
            await window.Clipboard!.ClearAsync();
            window.Close();
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task UriListWithoutLocalFilesPreservesTheClipboardText()
    {
        var window = new Window();
        using var draft = new AgentImageDraft();
        try
        {
            window.Show();
            var clipboard = window.Clipboard!;
            const string Address = "https://example.invalid/page";
            await clipboard.SetDataAsync(new UriListTransfer(Address));
            Assert.Equal(Address, await draft.ImportClipboardAsync(clipboard)!);
            Assert.Empty(draft.Items);
            Assert.Empty(draft.Error);
        }
        finally
        {
            await window.Clipboard!.ClearAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ChangedServiceRequiresAnotherSendAndRejectionDoesNotPopulateModelHistory()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var agent = new OpsAgentService(manager);
        var composer = new MainViewModel(manager, agent).Composer;
        var session = manager.Conversations.Current;
        var window = new Window();
        var original = AppSettings.Current.Ai;
        var directory = Directory.CreateTempSubdirectory("vesper-images-");
        try
        {
            window.Show();
            var path = Path.Join(directory.FullName, "private.png");
            await File.WriteAllBytesAsync(path, Encode(SKEncodedImageFormat.Png), TestContext.Current.CancellationToken);
            await composer.BeginImport().Images.ImportFilesAsync([(await window.StorageProvider.TryGetFileFromPathAsync(path))!]);
            var image = Assert.Single(composer.Images.Items);
            host.Ai.Model = "gateway-error";
            AppSettings.Current.Ai = AiCatalog.FromSettings(host.Ai);
            manager.Conversations.ApplyCatalog(original);
            Assert.True(manager.Conversations.SelectModel(session, host.Ai.Reference));
            await composer.SendCommand.ExecuteAsync(null);
            Assert.NotEmpty(composer.Error);
            Assert.Empty(session.ChatMessages);
            Assert.Same(image, Assert.Single(composer.Images.Items));

            await composer.SendCommand.ExecuteAsync(null);
            var question = session.ChatMessages[0];
            Assert.True(question.CanRestore);
            Assert.False(session.HasImageHistory);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.Send), composer.SendTip);
            Assert.DoesNotContain("synthetic-marker", session.ChatMessages[1].GetResponseMarkdown(), StringComparison.Ordinal);

            composer.Prompt = "unsent";
            composer.Restore(question);
            Assert.Equal("unsent", composer.Prompt);
            Assert.False(composer.Images.HasItems);
            composer.Prompt = string.Empty;
            composer.Restore(question);
            Assert.Equal(image.Data, Assert.Single(composer.Images.Items).Data);
            Assert.Equal(2, session.ChatMessages.Count);
        }
        finally
        {
            window.Close();
            AppSettings.Current.Ai = original;
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task DiscardDuringDropDoesNotReviveImagesOrCancelSubsequentImports()
    {
        var window = new Window();
        using var draft = new AgentImageDraft();
        var directory = Directory.CreateTempSubdirectory("vesper-images-");
        try
        {
            window.Show();
            var path = Path.Join(directory.FullName, "file.png");
            await File.WriteAllBytesAsync(path, Encode(SKEncodedImageFormat.Png), TestContext.Current.CancellationToken);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(path))!));
            var pending = draft.ImportDropAsync(transfer);
            var picker = draft.Revision;
            draft.Discard();
            await draft.ImportFilesAsync([(await window.StorageProvider.TryGetFileFromPathAsync(path))!], picker);
            await draft.ImportFilesAsync([(await window.StorageProvider.TryGetFileFromPathAsync(path))!]);
            await pending;
            var image = Assert.Single(draft.Items);
            Assert.True(image.IsReady, image.Error);
            Assert.True(draft.CanSend);
        }
        finally
        {
            window.Close();
            directory.Delete(true);
        }
    }

    private static byte[] Encode(SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(40, 24);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Red);
        using var paint = new SKPaint { Color = SKColors.Blue };
        canvas.DrawRect(20, 0, 20, 24, paint);
        using var data = bitmap.Encode(format, 100);
        return data.ToArray();
    }

    // X11 对外声明 text/uri-list，过滤非本地 URI 后只留下文字项。
    private sealed class UriListTransfer(string text) : IAsyncDataTransfer
    {
        public IReadOnlyList<DataFormat> Formats { get; } = [DataFormat.File, DataFormat.Text];
        public IReadOnlyList<IAsyncDataTransferItem> Items { get; } = [DataTransferItem.CreateText(text)];

        public void Dispose()
        {
        }
    }
}
