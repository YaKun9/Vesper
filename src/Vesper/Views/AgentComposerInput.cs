using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

/// <summary>只处理 AI 输入区的键盘、焦点和本地数据传输，不经过终端或文件窗口。</summary>
internal sealed class AgentComposerInput
{
    private readonly TextBox _input;
    private readonly Border _target;
    private AgentComposerViewModel? _composer;
    private bool _previewing;

    internal AgentComposerInput(TextBox input, Border target)
    {
        _input = input;
        _target = target;
        input.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        input.LostFocus += (_, _) => _composer?.Menu.Dismiss();
        input.PastingFromClipboard += OnPaste;
        DragDrop.AddDragOverHandler(target, OnDragOver);
        DragDrop.AddDragLeaveHandler(target, OnDragLeave);
        DragDrop.AddDropHandler(target, OnDrop);
    }

    internal void Bind(AgentComposerViewModel? composer)
    {
        if (_composer is not null)
        {
            _composer.LeavingDraft -= CaptureSelection;
            _composer.SelectionRequested -= Select;
        }
        _composer = composer;
        if (composer is not null)
        {
            composer.LeavingDraft += CaptureSelection;
            composer.SelectionRequested += Select;
        }
    }

    internal async Task PickAsync()
    {
        var vm = _composer!;
        var draft = vm.BeginImport();
        var revision = draft.Images.Revision;
        var start = _input.SelectionStart;
        var end = _input.SelectionEnd;
        try
        {
            var title = AppLangResources.Get(ComposerAddImage);
            var files = await TopLevel.GetTopLevel(_input)!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType(title)
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"],
                    MimeTypes = ["image/png", "image/jpeg", "image/webp"],
                    AppleUniformTypeIdentifiers = ["public.png", "public.jpeg", "org.webmproject.webp"],
                }],
            });
            await draft.Images.ImportFilesAsync(files, revision);
        }
        catch (Exception)
        {
            if (draft == _composer?.Draft && revision == draft.Images.Revision)
            {
                vm.ShowError(ImageUnreadable);
            }
        }
        if (draft == _composer?.Draft && revision == draft.Images.Revision)
        {
            Select(start, end, true);
        }
    }

    internal async Task PreviewAsync(AgentImage image)
    {
        if (_previewing || !image.IsReady)
        {
            return;
        }
        _previewing = true;
        var vm = _composer!;
        var draft = vm.Draft;
        using var stop = new CancellationTokenSource();
        Bitmap? original = null;
        try
        {
            // 对话框只需适配视口的小图。用户主动放大时才解码原图，关闭后释放两份位图。
            var window = TopLevel.GetTopLevel(_input)!;
            var height = window.ClientSize.Height * 0.55;
            var edge = (int)Math.Clamp(Math.Max(480, height) * window.RenderScaling, 480, 1024);
            using var preview = await AgentImageDecoder.DecodeAsync(() => image.OpenScaled(edge), stop.Token);
            if (_composer?.Draft != draft || !vm.Contains(image))
            {
                return;
            }
            var photo = new Image { Source = preview, Stretch = Stretch.Uniform };
            var viewport = new ScrollViewer
            {
                Content = photo,
                Height = height,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            var zoom = new TKCode.Arc.Button { Content = AppLangResources.Get(ComposerZoom), Variant = ButtonVariant.Secondary };
            zoom.Click += OnZoom;
            var panel = new StackPanel { Spacing = 6, Children = { viewport, zoom } };
            await Dialog.ShowAsync(_input, AppLangResources.Get(ComposerPreview), panel, null, new DialogAction(AppLangResources.Get(ComposerClose), true));
            zoom.Click -= OnZoom;
            photo.Source = null;

            async void OnZoom(object? sender, RoutedEventArgs e)
            {
                var expand = double.IsNaN(photo.Width);
                if (expand && original is null && Math.Max(image.Content!.Width, image.Content.Height) > edge)
                {
                    zoom.IsEnabled = false;
                    try
                    {
                        var bitmap = await AgentImageDecoder.DecodeAsync(image.OpenPreview, stop.Token);
                        if (stop.IsCancellationRequested)
                        {
                            bitmap.Dispose();
                            return;
                        }
                        original = bitmap;
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        return;
                    }
                    zoom.IsEnabled = true;
                }

                var source = expand ? original ?? preview : preview;
                photo.Source = source;
                photo.Width = expand ? source.PixelSize.Width : double.NaN;
                photo.Height = expand ? source.PixelSize.Height : double.NaN;
                viewport.HorizontalScrollBarVisibility = viewport.VerticalScrollBarVisibility = expand ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            }
        }
        finally
        {
            stop.Cancel();
            original?.Dispose();
            _previewing = false;
        }
    }

    private void CaptureSelection(AgentDraft draft)
    {
        draft.SelectionStart = _input.SelectionStart;
        draft.SelectionEnd = _input.SelectionEnd;
        // TextBox 被所有标签复用。换页时连同撤销栈一起隔离，避免撤销恢复上一页正文。
        _input.IsUndoEnabled = false;
    }

    private void Select(int start, int end, bool focus)
    {
        _input.IsUndoEnabled = true;
        if (focus)
        {
            _input.Focus();
        }
        _input.CaretIndex = end;
        _input.SelectionStart = start;
        _input.SelectionEnd = end;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Tab or Key.Up or Key.Down or Key.Escape) || _composer is not { } vm || e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }
        // 输入法组字时，这些按键应交给候选框处理。
        if (_input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is { PreeditText.Length: > 0 })
        {
            return;
        }

        if (vm.Menu.IsOpen)
        {
            switch (e.Key)
            {
                case Key.Up:
                case Key.Down:
                    vm.Menu.Move(e.Key == Key.Up ? -1 : 1);
                    e.Handled = true;
                    return;
                case Key.Tab:
                    vm.Menu.Complete();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    vm.Menu.Dismiss();
                    e.Handled = true;
                    return;
            }
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (vm.SendCommand.CanExecute(null))
            {
                vm.SendCommand.Execute(null);
            }
        }
    }

    private async void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (e is not PastingFromClipboardEventArgs { Clipboard: { } clipboard })
        {
            return;
        }
        var draft = _composer!.BeginImport();
        var paste = draft.Images.ImportClipboardAsync(clipboard);
        if (paste is null)
        {
            return;
        }
        e.Handled = true;
        var text = await paste;
        if (text.IsNotEmpty() && draft == _composer?.Draft)
        {
            _input.SelectedText = text;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var accept = AgentImageDraft.CanImport(e.DataTransfer);
        _target.Classes.Set("drag-over", accept);
        e.DragEffects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => _target.Classes.Set("drag-over", false);

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        _target.Classes.Set("drag-over", false);
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;
        if (AgentImageDraft.CanImport(e.DataTransfer))
        {
            e.DragEffects = DragDropEffects.Copy;
            var draft = _composer!.BeginImport();
            await draft.Images.ImportDropAsync(e.DataTransfer);
            if (draft == _composer?.Draft)
            {
                _input.Focus();
            }
        }
    }
}
