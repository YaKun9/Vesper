using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.Views;

/// <summary>只在可见区域保留缩略图。滚动离屏、标签切换和容器复用时立即释放。</summary>
public sealed class AgentImageThumbnail : Image
{
    public static readonly StyledProperty<AgentImage?> AttachmentProperty =
        AvaloniaProperty.Register<AgentImageThumbnail, AgentImage?>(nameof(Attachment));

    private AgentImage? _observed;
    private CancellationTokenSource? _loading;
    private Rect _viewport;

    public AgentImage? Attachment
    {
        get => GetValue(AttachmentProperty);
        set => SetValue(AttachmentProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EffectiveViewportChanged += OnViewportChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EffectiveViewportChanged -= OnViewportChanged;
        _viewport = default;
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == AttachmentProperty || change.Property == IsVisibleProperty || change.Property == BoundsProperty)
        {
            UpdateVisibleImage();
        }
    }

    private void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        _viewport = e.EffectiveViewport;
        UpdateVisibleImage();
    }

    private void UpdateVisibleImage() => Observe(IsEffectivelyVisible && _viewport.Intersects(new Rect(Bounds.Size)) ? Attachment : null);

    private void Observe(AgentImage? image)
    {
        if (_observed == image)
        {
            return;
        }
        _observed?.PropertyChanged -= OnImageChanged;
        _loading?.Cancel();
        _loading = null;
        if (Source is Bitmap bitmap)
        {
            Source = null;
            bitmap.Dispose();
        }
        _observed = image;
        if (image is not null)
        {
            image.PropertyChanged += OnImageChanged;
            if (image.IsReady)
            {
                Load(image);
            }
        }
    }

    private void OnImageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentImage.IsReady) && sender is AgentImage { IsReady: true } image)
        {
            Load(image);
        }
    }

    private async void Load(AgentImage image)
    {
        using var source = new CancellationTokenSource();
        _loading = source;
        try
        {
            var bitmap = await AgentImageDecoder.DecodeAsync(image.OpenThumbnail, source.Token);
            if (source.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }
            Source = bitmap;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // 视口已变化。
        }
        finally
        {
            if (_loading == source)
            {
                _loading = null;
            }
        }
    }
}
