using System.Collections.ObjectModel;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

/// <summary>一个会话独占的附件草稿。异步导入只回填原位置，不读取当前标签或服务。</summary>
public sealed class AgentImageDraft : ObservableObject, IDisposable
{
    private const int ImageLimit = 4;
    private const int MessageBytes = 8 * 1024 * 1024;
    private readonly ObservableCollection<AgentImage> _items = [];
    private readonly AgentImageStore _store = new();
    private readonly Dictionary<AgentImage, CancellationTokenSource> _loading = [];
    private AppLangResourceKind? _error;
    private bool _textSkipped;
    private int _clipboardRequests;
    private bool _disposed;

    public AgentImageDraft()
    {
        Items = new ReadOnlyObservableCollection<AgentImage>(_items);
    }

    public ReadOnlyObservableCollection<AgentImage> Items { get; }
    public bool HasItems => _items.Count > 0;
    public bool RequestsPending => _clipboardRequests > 0 || _loading.Count > 0;
    public bool CanSend => HasItems && !RequestsPending && _error is null && _items.All(image => image.IsReady);
    public string Error => _error is { } error ? AppLangResources.Get(error) : string.Empty;
    public string Notice => _textSkipped ? AppLangResources.Get(ImageClipboardTextSkipped) : string.Empty;

    internal int Revision { get; private set; }

    public void Dispose()
    {
        _disposed = true;
        Clear();
    }

    internal static bool CanImport(IDataTransfer data) => HasImage(data.Formats);

    internal Task ImportFilesAsync(IReadOnlyList<IStorageItem> files, int? revision = null) => AddFilesAsync(files, false, revision);

    internal async Task ImportDropAsync(IDataTransfer data)
    {
        try
        {
            // 拖放对象只在事件期间有效，先同步取得位图或全部文件句柄。
            var files = await AgentImageTransfer.ReadFilesAsync(data, ImageLimit - _items.Count);
            var hasText = data.Formats.Contains(DataFormat.Text);
            if (AgentImageTransfer.UseBitmap(files, data.Formats))
            {
                using var placeholder = files.FirstOrDefault();
                if (HasCapacity(1))
                {
                    await AddBitmapAsync(data.TryGetBitmap(), hasText);
                }
            }
            else
            {
                await AddFilesAsync(files, hasText);
            }
        }
        catch (ImageImportException ex)
        {
            SetError(ex.Reason);
        }
        catch (Exception)
        {
            SetError(ImageUnreadable);
        }
    }

    // 已知纯文本时不接管 TextBox 的原生粘贴。异步剪贴板在读取后将纯文本交还原输入框。
    internal Task<string?>? ImportClipboardAsync(IClipboard clipboard)
    {
        try
        {
            var request = clipboard.TryGetDataAsync();
            if (request.IsCompletedSuccessfully && request.Result is { } data && !HasImage(data.Formats))
            {
                data.Dispose();
                return null;
            }
            return ReadClipboardAsync(request, Revision);
        }
        catch (Exception)
        {
            SetError(ImageUnreadable);
            return Task.FromResult<string?>(null);
        }
    }

    internal void Remove(AgentImage image)
    {
        if (_loading.Remove(image, out var source))
        {
            source.Cancel();
        }
        if (image.Content is { } content)
        {
            _store.Release(content);
        }
        _items.Remove(image);
        if (!HasItems)
        {
            _textSkipped = false;
        }
        NotifyState();
    }

    internal void DismissError() => SetError(null);

    // 转入历史只移交引用。失败消息恢复到草稿时另计一次引用，仍然复用同一份字节。
    internal AgentImage[] Take()
    {
        if (!HasItems)
        {
            Revision++;
            return [];
        }
        AgentImage[] images = [.. _items];
        Reset();
        return images;
    }

    internal void Restore(IReadOnlyList<AgentImage> images)
    {
        foreach (var original in images)
        {
            _store.Retain(original.Content!);
            _items.Add(original);
        }
        NotifyState();
    }

    internal void Discard()
    {
        foreach (var image in _items)
        {
            if (image.Content is { } content)
            {
                _store.Release(content);
            }
        }
        Reset();
    }

    internal void Clear()
    {
        _store.Clear();
        Reset();
    }

    internal void RefreshLanguage()
    {
        foreach (var image in _items)
        {
            image.RefreshLanguage();
        }
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(Error));
    }

    private static bool HasImage(IReadOnlyList<DataFormat> formats) => formats.Contains(DataFormat.File) || formats.Contains(DataFormat.Bitmap);

    private static async Task<AgentImageContent> LoadFileAsync(IStorageItem? item, CancellationToken ct)
    {
        if (item is null)
        {
            throw new ImageImportException(ImageUnreadable);
        }
        if (item is not IStorageFile file || file.Path is not { IsFile: true, IsUnc: false, Host.Length: 0 })
        {
            throw new ImageImportException(ImageUnsupported);
        }
        var extension = Path.GetExtension(file.Name);
        await using var stream = await file.OpenReadAsync();
        return await AgentImageDecoder.DecodeAsync(() => AgentImageDecoder.Decode(stream, extension, ct), ct);
    }

    private async Task<string?> ReadClipboardAsync(Task<IAsyncDataTransfer?> request, int revision)
    {
        _clipboardRequests++;
        NotifyState();
        Task import;
        try
        {
            using var data = await request;
            if (data is null || revision != Revision)
            {
                return null;
            }
            var files = await AgentImageTransfer.ReadFilesAsync(data, ImageLimit - _items.Count);
            var hasText = data.Formats.Contains(DataFormat.Text);
            if (AgentImageTransfer.UseBitmap(files, data.Formats))
            {
                using var placeholder = files.FirstOrDefault();
                if (revision != Revision || !HasCapacity(1))
                {
                    return null;
                }
                var bitmap = await data.TryGetBitmapAsync();
                import = AddBitmapAsync(bitmap, hasText, revision);
            }
            else if (files.Length > 0)
            {
                import = AddFilesAsync(files, hasText, revision);
            }
            else
            {
                // X11 将 text/uri-list 声明为文件，但只有本地 URI 才会生成文件项。网址仍按文字粘贴。
                var text = await data.TryGetTextAsync();
                return revision == Revision ? text : null;
            }
        }
        catch (Exception ex)
        {
            if (revision == Revision)
            {
                SetError(ex is ImageImportException error ? error.Reason : ImageUnreadable);
            }
            return null;
        }
        finally
        {
            if (revision == Revision)
            {
                _clipboardRequests--;
                NotifyState();
            }
        }
        await import;
        return null;
    }

    private async Task AddFilesAsync(IReadOnlyList<IStorageItem?> files, bool hasText, int? revision = null)
    {
        try
        {
            if (files.Count == 0 || !BeginImport(files.Count, hasText, revision))
            {
                return;
            }
            var imports = new Task[files.Count];
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                imports[i] = ImportAsync(ct => LoadFileAsync(file, ct));
            }
            await Task.WhenAll(imports);
        }
        finally
        {
            foreach (var file in files)
            {
                file?.Dispose();
            }
        }
    }

    private async Task AddBitmapAsync(Bitmap? bitmap, bool hasText, int? revision = null)
    {
        using (bitmap)
        {
            if (BeginImport(1, hasText, revision))
            {
                if (bitmap is null)
                {
                    SetError(ImageUnreadable);
                    return;
                }
                await ImportAsync(ct => AgentImageDecoder.DecodeAsync(() => AgentImageDecoder.Decode(bitmap), ct));
            }
        }
    }

    private bool HasCapacity(int files)
    {
        if (files <= ImageLimit - _items.Count)
        {
            return true;
        }
        SetError(ImageCountLimit);
        return false;
    }

    private bool BeginImport(int count, bool hasText, int? revision)
    {
        if (_disposed || revision.HasValue && revision != Revision || !HasCapacity(count))
        {
            return false;
        }
        _error = null;
        _textSkipped = hasText;
        return true;
    }

    private async Task ImportAsync(Func<CancellationToken, Task<AgentImageContent>> load)
    {
        var image = new AgentImage();
        using var source = new CancellationTokenSource();
        _loading.Add(image, source);
        _items.Add(image);
        NotifyState();
        try
        {
            var content = await load(source.Token);
            source.Token.ThrowIfCancellationRequested();
            if (content.Bytes.Length > MessageBytes - _items.Sum(item => item.Content?.Bytes.Length ?? 0))
            {
                throw new ImageImportException(ImageMessageLimit);
            }
            image.SetContent(_store.Retain(content));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // 已移除或关页，解码结束也不再回填。
        }
        catch (ImageImportException ex)
        {
            image.Fail(ex.Reason);
        }
        catch (Exception)
        {
            image.Fail(ImageUnreadable);
        }
        finally
        {
            if (_loading.Remove(image))
            {
                NotifyState();
            }
        }
    }

    private void SetError(AppLangResourceKind? error)
    {
        _error = error;
        NotifyState();
    }

    private void Reset()
    {
        Revision++;
        _clipboardRequests = 0;
        foreach (var source in _loading.Values)
        {
            source.Cancel();
        }
        _loading.Clear();
        _items.Clear();
        _error = null;
        _textSkipped = false;
        NotifyState();
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(RequestsPending));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(Notice));
    }
}
