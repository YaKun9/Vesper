using System.Buffers.Binary;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using Vesper.Localization;
using Vesper.Models;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>导入时去除源数据的 EXIF 等附加信息。单次只展开一张大位图，避免多个标签同时粘贴时叠加解码峰值。</summary>
internal static class AgentImageDecoder
{
    private const int MaxSourceBytes = 16 * 1024 * 1024;
    private const int MaxPixels = 16_000_000;
    private const int MaxImageBytes = 4 * 1024 * 1024;
    private static readonly SemaphoreSlim _gate = new(1, 1);

    internal static async Task<T> DecodeAsync<T>(Func<T> decode, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(decode, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static AgentImageContent Decode(Stream stream, string extension, CancellationToken ct)
    {
        var length = stream.Length;
        if (length > MaxSourceBytes)
        {
            throw new ImageImportException(ImageSourceTooLarge);
        }
        if (length <= 0)
        {
            throw new ImageImportException(ImageUnreadable);
        }
        using var source = SKData.Create((int)length);
        stream.ReadExactly(source.Span);
        ct.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1)
        {
            throw new ImageImportException(ImageUnreadable);
        }
        using var codec = SKCodec.Create(source) ?? throw new ImageImportException(ImageUnreadable);
        var format = codec.EncodedFormat;
        if (!MatchesExtension(format, extension))
        {
            throw new ImageImportException(ImageUnsupported);
        }
        var info = codec.Info;
        CheckSize(info.Width, info.Height);
        if (IsAnimated(format, source.AsSpan()) || codec.FrameCount > 1)
        {
            throw new ImageImportException(ImageAnimated);
        }

        using var bitmap = new SKBitmap(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
        {
            throw new ImageImportException(ImageUnreadable);
        }
        ct.ThrowIfCancellationRequested();
        if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft)
        {
            return Encode(bitmap, format);
        }
        using var upright = Orient(bitmap, codec.EncodedOrigin);
        return Encode(upright, format);
    }

    internal static AgentImageContent Decode(Bitmap source)
    {
        var size = source.PixelSize;
        CheckSize(size.Width, size.Height);
        using var bitmap = new SKBitmap(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var target = new LockedFramebuffer(bitmap.GetPixels(), size, bitmap.RowBytes, source.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul, null);
        source.CopyPixels(target);
        return Encode(bitmap, SKEncodedImageFormat.Png);
    }

    private static bool MatchesExtension(SKEncodedImageFormat format, string extension)
    {
        return format switch
        {
            SKEncodedImageFormat.Png => extension.EqualsIgnoreCase(".png"),
            SKEncodedImageFormat.Jpeg => extension.EqualsIgnoreCase(".jpg") || extension.EqualsIgnoreCase(".jpeg"),
            SKEncodedImageFormat.Webp => extension.EqualsIgnoreCase(".webp"),
            _ => false,
        };
    }

    // 部分解码器只能看到动画的首帧。检查 WebP 的动画标志和 PNG 首个 IDAT 之前的动画控制块。
    private static bool IsAnimated(SKEncodedImageFormat format, ReadOnlySpan<byte> data)
    {
        if (format == SKEncodedImageFormat.Webp)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8)
            {
                throw new ImageImportException(ImageUnreadable);
            }
            return data.Length > 20 && data.Slice(12, 4).SequenceEqual("VP8X"u8) && (data[20] & 2) != 0;
        }
        if (format != SKEncodedImageFormat.Png)
        {
            return false;
        }
        // 即便末尾截断，Skia 仍可能返回成功。IEND 的长度及 CRC 均是固定值。
        ReadOnlySpan<byte> end = [.. "\0\0\0\0IEND"u8, 0xae, 0x42, 0x60, 0x82];
        if (!data.EndsWith(end))
        {
            throw new ImageImportException(ImageUnreadable);
        }
        data = data[8..];
        while (data.Length >= 12)
        {
            var tag = data.Slice(4, 4);
            if (tag.SequenceEqual("IDAT"u8))
            {
                return false;
            }
            if (tag.SequenceEqual("acTL"u8))
            {
                return true;
            }
            var size = BinaryPrimitives.ReadUInt32BigEndian(data);
            if (size > data.Length - 12)
            {
                break;
            }
            data = data[((int)size + 12)..];
        }
        throw new ImageImportException(ImageUnreadable);
    }

    private static void CheckSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
        {
            throw new ImageImportException(ImagePixelLimit);
        }
    }

    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        var w = source.Width;
        var h = source.Height;
        var matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => throw new ImageImportException(ImageUnreadable),
        };
        var target = origin >= SKEncodedOrigin.LeftTop ? new SKBitmap(h, w) : new SKBitmap(w, h);
        using var canvas = new SKCanvas(target);
        canvas.Clear();
        canvas.SetMatrix(in matrix);
        canvas.DrawBitmap(source, 0, 0);
        return target;
    }

    private static AgentImageContent Encode(SKBitmap bitmap, SKEncodedImageFormat format)
    {
        using var pixels = bitmap.PeekPixels();
        var (result, type) = format switch
        {
            SKEncodedImageFormat.Png => (pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub | SKPngEncoderFilterFlags.Up, 3)), "image/png"),
            SKEncodedImageFormat.Jpeg => (pixels.Encode(new SKJpegEncoderOptions(94)), "image/jpeg"),
            SKEncodedImageFormat.Webp => (pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 35)), "image/webp"),
            _ => throw new ImageImportException(ImageUnsupported),
        };
        using var encoded = result ?? throw new ImageImportException(ImageUnreadable);
        if (encoded.Size > MaxImageBytes)
        {
            throw new ImageImportException(ImageEncodedLimit);
        }
        return new AgentImageContent(encoded.ToArray(), type, bitmap.Width, bitmap.Height);
    }
}

internal sealed class ImageImportException(AppLangResourceKind reason) : Exception
{
    internal AppLangResourceKind Reason { get; } = reason;
}
