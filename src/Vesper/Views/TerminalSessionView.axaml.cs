using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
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
        BindSession(DataContext as SshSessionService);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        AppSettings.Current.TerminalAppearanceChanged -= ApplyTerminalAppearance;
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
        if (session.OpenFiles() is not { } workspace)
        {
            await TKCode.Arc.Dialog.ShowAsync(this, AppLangResources.Get(AppLangResourceKind.FilesTitle), null, AppLangResources.Get(AppLangResourceKind.FilesUnavailable));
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

    private void OnDataContextChanged(object? sender, EventArgs e) => BindSession(DataContext as SshSessionService);

    private void BindSession(SshSessionService? next)
    {
        if (ReferenceEquals(_session, next))
        {
            if (_session is not null)
            {
                Terminal.Snapshot = _session.CaptureFrame(force: true);
            }
            return;
        }

        UnbindSession();
        _session = next;

        if (_session is not null)
        {
            _session.FrameUpdated += OnTerminalFrameUpdated;
            Terminal.Snapshot = _session.CaptureFrame(force: true);
            SyncSizeToSession(Terminal.Bounds.Size);
        }
    }

    private void UnbindSession()
    {
        if (_session is null)
        {
            return;
        }

        _session.FrameUpdated -= OnTerminalFrameUpdated;
        _session = null;
    }

    private void OnTerminalFrameUpdated(FrameSnapshot snapshot)
    {
        // 会话可在 SSH 读线程持锁发帧，视图只排队渲染，不在回调里同步操作 UI。
        Dispatcher.UIThread.Post(() => Terminal.Snapshot = snapshot, DispatcherPriority.Render);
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
            if (source.InputConnectionId is { } id && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                var broadcast = _sessionManager?.CapturePasteBroadcast(source);
                var pasted = await clipboard.TryGetTextAsync();
                if (pasted.IsNotEmpty() && ReferenceEquals(_session, source) && source.InputConnectionId == id)
                {
                    source.SendText(id, pasted);
                    broadcast?.Invoke(pasted);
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
}
