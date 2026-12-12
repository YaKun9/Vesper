using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class TerminalSessionView : UserControl
{
    private SshSessionService? _session;
    private SessionManager? _sessionManager;
    private FrameBinding? _binding;
    private Visual[] _ancestors = [];

    public TerminalSessionView()
    {
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;
        Terminal.PointerPressed += (_, _) => Terminal.Focus();
        Terminal.PointerChanged += OnTerminalPointerChanged;
        Terminal.SizeChanged += OnTerminalSizeChanged;
        Terminal.TextEntered += OnTerminalTextEntered;
        Terminal.KeyDown += OnTerminalKeyDown;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyTerminalAppearance();
        AppSettings.Current.TerminalAppearanceChanged += ApplyTerminalAppearance;
        _sessionManager ??= App.Services?.GetService<SessionManager>();
        _ancestors = [this, .. this.GetVisualAncestors()];
        foreach (var ancestor in _ancestors)
        {
            ancestor.PropertyChanged += OnAncestorChanged;
        }
        UpdateBinding();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AppSettings.Current.TerminalAppearanceChanged -= ApplyTerminalAppearance;
        foreach (var ancestor in _ancestors)
        {
            ancestor.PropertyChanged -= OnAncestorChanged;
        }
        _ancestors = [];
        UnbindSession();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSessionAction(object? sender, TKCode.Arc.MenuEntryClickedEventArgs e)
    {
        // 菜单打开期间可能刚好断线，不能用原来的操作中断正在进行的重试。
        if (_session is not { IsConnected: true } session)
        {
            return;
        }

        if (ReferenceEquals(e.Entry, ReconnectAction))
        {
            session.ConnectCommand.Execute(null);
        }
        else if (ReferenceEquals(e.Entry, DisconnectAction))
        {
            session.DisconnectCommand.Execute(null);
        }
        Terminal.Focus();
    }

    private async void OnOpenFiles(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }
        var preparing = session.PreparingFiles;
        if (session.OpenFiles() is not { } workspace)
        {
            var message = preparing ? AppLangResourceKind.FilesPreparing : AppLangResourceKind.FilesUnavailable;
            await TKCode.Arc.Dialog.ShowAsync(this, AppLangResources.Get(AppLangResourceKind.FilesTitle), null, AppLangResources.Get(message));
            return;
        }
        foreach (var opened in owner.OwnedWindows.OfType<RemoteFilesWindow>())
        {
            if (opened.DataContext is RemoteFilesViewModel files && files.IsBoundTo(workspace))
            {
                opened.Activate();
                return;
            }
        }

        var main = App.Services.GetRequiredService<MainViewModel>();
        var browser = new RemoteFilesWindow { DataContext = new RemoteFilesViewModel(session, workspace, main) };
        browser.Show(owner);
    }

    private void OnDataContextChanged(object? sender, EventArgs e) => UpdateBinding();

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
        {
            UpdateBinding();
        }
    }

    private void UpdateBinding()
    {
        var visible = _ancestors.Length > 0 && !_ancestors.Any(v => !v.IsVisible || v is Window { WindowState: WindowState.Minimized });
        var next = visible ? DataContext as SshSessionService : null;
        if (ReferenceEquals(_session, next))
        {
            return;
        }

        UnbindSession();
        _session = next;
        if (next is not null)
        {
            SyncSizeToSession(Terminal.Bounds.Size);
            _binding = new FrameBinding(this);
            next.ViewportScrolled += _binding.RequestViewport;
            Terminal.Snapshot = next.SubscribeFrames(_binding.Publish);
        }
    }

    private void UnbindSession()
    {
        if (_session is not null)
        {
            _session.ViewportScrolled -= _binding!.RequestViewport;
            _session.FrameUpdated -= _binding.Publish;
            _binding = null;
            _session = null;
            Terminal.Snapshot = null;
        }
    }

    private void ApplyTerminalAppearance()
    {
        var settings = AppSettings.Current;
        Terminal.FontFamily = settings.ResolveTerminalFontFamily();
        Terminal.FontSize = settings.TerminalFontSize;
        Terminal.LineHeight = settings.TerminalLineHeight;
        Terminal.CursorBlink = settings.TerminalCursorBlink;
        Terminal.MinimumContrastRatio = settings.TerminalMinimumContrastRatio;
        SyncSizeToSession(Terminal.Bounds.Size);
    }

    private void OnTerminalSizeChanged(object? sender, SizeChangedEventArgs e) => SyncSizeToSession(e.NewSize);

    private void OnTerminalPointerChanged(object? sender, TerminalPointerEventArgs e)
    {
        if (_session is null || e.Kind != TerminalPointerKind.Wheel || e.WheelDelta == 0)
        {
            return;
        }

        // 历史输出由 TerminalCore 管理；滚轮在本地移动视口，不作为远端鼠标事件发送。
        const int LinesPerNotch = 3;
        var lines = (long)Math.Ceiling(Math.Abs(e.WheelDelta) * LinesPerNotch);
        _session.ScrollViewport(e.WheelDelta > 0 ? -lines : lines);
        e.Handled = true;
    }

    private void SyncSizeToSession(Size availableSize)
    {
        if (_session is null || availableSize.Width <= 0 || availableSize.Height <= 0)
        {
            return;
        }

        var size = Terminal.GridSizeFor(availableSize);
        _session.Resize(size.Columns, size.Rows, size.CellWidth, size.CellHeight);
    }

    private void OnTerminalTextEntered(object? sender, string text)
    {
        if (_session is null || text.IsEmpty())
        {
            return;
        }

        RouteText(text);
    }

    private async void OnTerminalKeyDown(object? sender, KeyEventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        // 先消费快捷键并固定连接，剪贴板返回时原标签解绑或连接换代则取消整次粘贴。
        if (ctrl && shift && e.Key == Key.V)
        {
            e.Handled = true;
            var source = _session;
            var binding = _binding;
            if (source.InputConnectionId is { } id && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                var broadcast = _sessionManager?.CapturePasteBroadcast(source);
                var pasted = await clipboard.TryGetTextAsync();
                if (pasted.IsNotEmpty() && ReferenceEquals(_binding, binding) && ReferenceEquals(_session, source) && source.InputConnectionId == id)
                {
                    var data = Encoding.UTF8.GetBytes(pasted);
                    source.WriteToStream(id, data);
                    broadcast?.Invoke(data);
                }
            }
            return;
        }

        // 常用控制组合键 (Ctrl+A ~ Ctrl+Z)
        if (ctrl && !shift && e.Key >= Key.A && e.Key <= Key.Z)
        {
            var ctrlCode = (char)(e.Key - Key.A + 1);
            RouteText(ctrlCode.ToString());
            e.Handled = true;
            return;
        }

        var seq = e.Key switch
        {
            Key.Enter => "\r",
            Key.Back => "\x7f",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up => "\x1b[A",
            Key.Down => "\x1b[B",
            Key.Right => "\x1b[C",
            Key.Left => "\x1b[D",
            Key.Home => "\x1b[H",
            Key.End => "\x1b[F",
            Key.Insert => "\x1b[2~",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            Key.F1 => "\x1bOP",
            Key.F2 => "\x1bOQ",
            Key.F3 => "\x1bOR",
            Key.F4 => "\x1bOS",
            Key.F5 => "\x1b[15~",
            Key.F6 => "\x1b[17~",
            Key.F7 => "\x1b[18~",
            Key.F8 => "\x1b[19~",
            Key.F9 => "\x1b[20~",
            Key.F10 => "\x1b[21~",
            Key.F11 => "\x1b[23~",
            Key.F12 => "\x1b[24~",
            _ => null,
        };

        if (seq is not null)
        {
            RouteText(seq);
            e.Handled = true;
        }
    }

    private void RouteText(string text)
    {
        if (_session is null)
        {
            return;
        }

        if (_sessionManager is not null)
        {
            _sessionManager.RouteText(_session, text);
        }
        else
        {
            _session.SendText(text);
        }
    }

    // 每次绑定都有独立的槽。旧回调只能清空自己的槽，同一会话解绑再绑定也不会串帧。
    private sealed class FrameBinding(TerminalSessionView view)
    {
        private readonly Lock _gate = new();
        private FrameSnapshot? _latest;
        private bool _scheduled;
        private bool _viewportRequested;

        internal void Publish(FrameSnapshot snapshot)
        {
            lock (_gate)
            {
                _latest = snapshot;
                if (_scheduled)
                {
                    return;
                }
                _scheduled = true;
            }
            // 空闲后的首包直接交给渲染队列，不为按键回显多等一个刷新周期。
            Dispatcher.UIThread.Post(Render, DispatcherPriority.Render);
        }

        // 滚动只在 UI 线程发起。按窗口帧抓取，逐个事件仍会立即移动核心视口。
        internal void RequestViewport()
        {
            _viewportRequested = true;
            lock (_gate)
            {
                if (_scheduled)
                {
                    return;
                }
                _scheduled = true;
            }
            RequestFrame();
        }

        private void RequestFrame() => TopLevel.GetTopLevel(view)!.RequestAnimationFrame(_ => Render());

        private void Render()
        {
            if (!ReferenceEquals(view._binding, this))
            {
                return;
            }
            if (_viewportRequested)
            {
                _viewportRequested = false;
                view._session!.PublishViewport();
            }

            // 只在锁内交换快照。调用终端核心或控件时不能持有此锁。
            FrameSnapshot frame;
            lock (_gate)
            {
                if (_latest is null)
                {
                    _scheduled = false;
                    return;
                }
                frame = _latest;
                _latest = null;
            }
            view.Terminal.Snapshot = frame;
            RequestFrame();
        }
    }
}
