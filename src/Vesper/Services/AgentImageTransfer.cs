using Avalonia.Input;
using Avalonia.Platform.Storage;
using Vesper.Localization;

namespace Vesper.Services;

/// <summary>在剪贴板或拖放数据有效期间选取唯一来源。真实文件优先，保留失败项的原始位置。</summary>
internal static class AgentImageTransfer
{
    internal static ValueTask<IStorageItem?[]> ReadFilesAsync(IDataTransfer data, int available)
    {
        if (!data.Formats.Contains(DataFormat.File))
        {
            return ValueTask.FromResult<IStorageItem?[]>([]);
        }
        return ReadFilesAsync(data.Items.Where(item => item.Formats.Contains(DataFormat.File)), data.Formats, available, static item => ValueTask.FromResult(item.TryGetFile()));
    }

    internal static ValueTask<IStorageItem?[]> ReadFilesAsync(IAsyncDataTransfer data, int available)
    {
        if (!data.Formats.Contains(DataFormat.File))
        {
            return ValueTask.FromResult<IStorageItem?[]>([]);
        }
        return ReadFilesAsync(data.Items.Where(item => item.Formats.Contains(DataFormat.File)), data.Formats, available, static item => new ValueTask<IStorageItem?>(item.TryGetFileAsync()));
    }

    // Windows OLE 可将同一张图同时表示为虚拟文件和位图。不能打开该文件流，也不能吞掉本地文件的读取错误。
    internal static bool UseBitmap(IStorageItem?[] files, IReadOnlyList<DataFormat> formats)
    {
        return formats.Contains(DataFormat.Bitmap) && files is [] or [IStorageFile { Path.Scheme: "virtual-file" }];
    }

    private static async ValueTask<IStorageItem?[]> ReadFilesAsync<T>(IEnumerable<T> offers, IReadOnlyList<DataFormat> formats, int available, Func<T, ValueTask<IStorageItem?>> read)
    {
        var items = offers.Take(available + 1).ToArray();
        if (items.Length > available)
        {
            // Avalonia.Win32 12.2.1 枚举 Items 时已启动 OLE 异步操作。必须归还全部虚拟文件才能结束操作。
            if (formats.Any(format => format.Identifier == "FileGroupDescriptorW"))
            {
                foreach (var offer in offers)
                {
                    (await ReadFileAsync(offer, read))?.Dispose();
                }
            }
            throw new ImageImportException(AppLangResourceKind.ImageCountLimit);
        }

        var files = new IStorageItem?[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            files[i] = await ReadFileAsync(items[i], read);
        }
        return files;
    }

    private static async ValueTask<IStorageItem?> ReadFileAsync<T>(T offer, Func<T, ValueTask<IStorageItem?>> read)
    {
        try
        {
            return await read(offer);
        }
        catch (Exception)
        {
            // 与系统返回空文件句柄一样，导入时在原位置显示无法读取。
            return null;
        }
    }
}
