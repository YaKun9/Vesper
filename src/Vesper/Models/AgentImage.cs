using System.Security.Cryptography;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;

namespace Vesper.Models;

/// <summary>一条消息内的图片和导入状态。草稿转入历史后，发送、缩略图和放大预览共用同一份编码字节。</summary>
public sealed class AgentImage : ObservableObject
{
    private AppLangResourceKind? _error;

    public bool IsPending => Content is null && _error is null;
    public bool IsReady => Content is not null;
    public string Error => _error is { } error ? AppLangResources.Get(error) : string.Empty;

    internal AgentImageContent? Content { get; private set; }
    internal ReadOnlyMemory<byte> Data => Content!.Bytes;
    internal string MediaType => Content!.MediaType;

    internal Bitmap OpenPreview()
    {
        using var stream = new MemoryStream(Content!.Bytes, writable: false);
        return new Bitmap(stream);
    }

    internal Bitmap OpenThumbnail() => OpenScaled(144);

    internal Bitmap OpenScaled(int longEdge)
    {
        var content = Content!;
        using var stream = new MemoryStream(content.Bytes, writable: false);
        if (Math.Max(content.Width, content.Height) <= longEdge)
        {
            return new Bitmap(stream);
        }
        // 超长截屏等比解码时短边可能被取整为 0，此时显式保留一个像素。
        if (Math.Min(content.Width, content.Height) * longEdge < Math.Max(content.Width, content.Height))
        {
            using var source = new Bitmap(stream);
            return source.CreateScaledBitmap(content.Width > content.Height ? new PixelSize(longEdge, 1) : new PixelSize(1, longEdge));
        }
        return content.Width >= content.Height ? Bitmap.DecodeToWidth(stream, longEdge) : Bitmap.DecodeToHeight(stream, longEdge);
    }

    internal void SetContent(AgentImageContent content)
    {
        Content = content;
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsReady));
    }

    internal void Fail(AppLangResourceKind error)
    {
        _error = error;
        OnPropertyChanged(nameof(IsPending));
        RefreshLanguage();
    }

    internal void RefreshLanguage() => OnPropertyChanged(nameof(Error));
}

internal sealed class AgentImageContent(byte[] bytes, string mediaType, int width, int height)
{
    internal byte[] Bytes { get; } = bytes;
    internal string MediaType { get; } = mediaType;
    internal int Width { get; } = width;
    internal int Height { get; } = height;
    internal string Digest { get; } = Convert.ToHexString(SHA256.HashData(bytes));
}
