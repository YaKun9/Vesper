using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class MainView : UserControl
{
    private const double ChatBottomThreshold = 24;

    private readonly string _declaredLayout;
    private MainViewModel? _vm;
    private SshSessionService? _chatSession;
    private bool _followChat = true;

    public MainView()
    {
        InitializeComponent();
        _declaredLayout = Dock.SaveLayout();

        var settings = AppSettings.Current;
        if (settings.DockLayout is { } saved)
        {
            // Arc 按 JSON 字符串保存所有位置的窗格 ID，包括浮动、自动隐藏和已关闭的窗格。
            if (saved.Contains("\"ai-settings\"", StringComparison.Ordinal))
            {
                settings.DockLayout = _declaredLayout;
                settings.TrySavePreferences();
            }
            else
            {
                Dock.LoadLayout(saved);
            }
        }

        Dock.LayoutChanged += (_, _) =>
        {
            SyncActivityBar();
            AppSettings.Current.DockLayout = Dock.SaveLayout();
            AppSettings.Current.TrySavePreferences();
        };

        Dock.ActivePaneChanged += OnDockActivePaneChanged;
        ChatScrollViewer.ScrollChanged += OnChatScrollChanged;
        AgentPromptInput.AddHandler(KeyDownEvent, OnAgentPromptKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += OnDataContextChanged;

        foreach (var pane in new[] { HostsPane, LogsPane, AgentPane })
        {
            pane.AttachedToVisualTree += OnActivityPaneVisualTreeChanged;
            pane.DetachedFromVisualTree += OnActivityPaneVisualTreeChanged;
        }
        SyncActivityBar();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ArcLanguage.Changed += OnLanguageChanged;
        SyncActivityBar();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ArcLanguage.Changed -= OnLanguageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => SyncActivityBar();

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.SessionManager.ActivationRequested -= OnSessionActivationRequested;
            _vm.SessionManager.Logs.CollectionChanged -= OnLogsCollectionChanged;
            _vm.SessionManager.PropertyChanged -= OnSessionManagerPropertyChanged;
        }

        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.SessionManager.ActivationRequested += OnSessionActivationRequested;
            _vm.SessionManager.Logs.CollectionChanged += OnLogsCollectionChanged;
            _vm.SessionManager.PropertyChanged += OnSessionManagerPropertyChanged;
            if (_vm.SessionManager.ActiveSession is { } initial)
            {
                Dispatcher.UIThread.Post(() => OnSessionActivationRequested(initial), DispatcherPriority.Loaded);
            }
        }
        SyncChatSession();
    }

    private void OnSessionManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SessionManager.ActiveSession))
        {
            SyncChatSession();
        }
    }

    private void SyncChatSession()
    {
        _chatSession?.ChatMessages.CollectionChanged -= OnChatMessagesChanged;
        _chatSession = _vm?.SessionManager.ActiveSession;
        _chatSession?.ChatMessages.CollectionChanged += OnChatMessagesChanged;
        FollowChatToEnd();
    }

    private void OnChatMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset ||
            e.NewItems?.OfType<AgentChatMessage>().Any(message => message.IsUser) == true)
        {
            FollowChatToEnd();
        }
    }

    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (!ChatScrollViewer.IsVisible || !ReferenceEquals(e.Source, ChatScrollViewer))
        {
            return;
        }

        var offset = ChatScrollViewer.Offset.Y;
        var maximum = ChatScrollViewer.ScrollBarMaximum.Y;
        var oldMaximum = Math.Max(0,
            ChatScrollViewer.Extent.Height - e.ExtentDelta.Y -
            (ChatScrollViewer.Viewport.Height - e.ViewportDelta.Y));
        if (maximum == oldMaximum || (maximum > oldMaximum && e.OffsetDelta.Y < 0))
        {
            _followChat = oldMaximum - offset <= ChatBottomThreshold;
        }
        else if (maximum - offset <= ChatBottomThreshold)
        {
            _followChat = true;
        }

        if (_followChat && maximum != oldMaximum && offset < maximum)
        {
            ChatScrollViewer.ScrollToEnd();
        }
        ChatJumpToBottom.IsVisible = !_followChat;
    }

    private void FollowChatToEnd()
    {
        _followChat = true;
        ChatScrollViewer.ScrollToEnd();
        ChatJumpToBottom.IsVisible = false;
    }

    private void OnChatJumpToBottom(object? sender, RoutedEventArgs e) => FollowChatToEnd();

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            Dispatcher.UIThread.Post(() => LogsScrollViewer.ScrollToEnd(), DispatcherPriority.Background);
        }
    }

    private void OnDockActivePaneChanged(object? sender, DockPaneEventArgs e)
    {
        SyncActivityBar();
        if (_vm is null)
        {
            return;
        }

        // 当用户在 DockDocumentArea 切换或点击某个终端会话标签页时，同步切换当前激活的会话与右侧 AI 上下文
        if (e.Pane?.DataContext is SshSessionService session)
        {
            _vm.SessionManager.ActiveSession = session;
        }
        else if (e.Pane?.Id is { } paneId)
        {
            var matched = _vm.SessionManager.Sessions.FirstOrDefault(s => s.DockId == paneId);
            if (matched is not null)
            {
                _vm.SessionManager.ActiveSession = matched;
            }
        }
    }

    private void OnSessionActivationRequested(SshSessionService session)
    {
        if (Dock.Workspace.FindPane(session.DockId) is { } pane)
        {
            Dock.Activate(pane);
        }
    }

    private void OnAgentPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None ||
            AgentPromptInput.GetVisualDescendants().OfType<TextPresenter>()
                .FirstOrDefault() is { PreeditText.Length: > 0 })
        {
            return;
        }

        e.Handled = true;
        if (_vm?.SendAgentPromptCommand.CanExecute(null) == true)
        {
            _vm.SendAgentPromptCommand.Execute(null);
        }
    }

    private void OnToggleToolCalls(object? sender, RoutedEventArgs e)
    {
        var message = (AgentChatMessage)((Control)sender!).DataContext!;
        message.IsToolCallsExpanded = !message.IsToolCallsExpanded;
    }

    private async void OnCopyAgentResponse(object? sender, RoutedEventArgs e)
    {
        var button = (TKCode.Arc.Button)sender!;
        if (button.Classes.Contains("copied") || TopLevel.GetTopLevel(button)?.Clipboard is not { } clipboard)
        {
            return;
        }

        var message = (AgentChatMessage)button.DataContext!;
        await clipboard.SetTextAsync(message.GetResponseMarkdown());
        button.Classes.Add("copied");
        DispatcherTimer.RunOnce(() => button.Classes.Remove("copied"), TimeSpan.FromSeconds(1.5));
    }

    private async void OnOpenHostEditor(object? sender, RoutedEventArgs e)
    {
        var vm = (MainViewModel)DataContext!;
        var host = ((TKCode.Arc.Button)sender!).CommandParameter as HostProfile;
        var dialog = new HostEditorWindow
        {
            DataContext = vm.CreateHostEditor(host)
        };
        var title = host is null ? AppLangResourceKind.AddHost : AppLangResourceKind.EditHost;
        dialog.Bind(Window.TitleProperty, new DynamicResourceExtension(AppLangResources.Key(title)));

        if (await dialog.ShowDialog<(HostProfile Host, bool ForceNewTab)?>(DialogOwner) is { } request)
        {
            await vm.ConnectHostAsync(request.Host, request.ForceNewTab);
        }
    }

    private bool IsPaneShown(DockPane pane) =>
        pane.IsAttachedToVisualTree() && pane.IsEffectivelyVisible &&
        (pane.State != DockPaneState.AutoHidden || ReferenceEquals(Dock.ActivePane, pane));

    private void OnActivityPaneVisualTreeChanged(object? sender, VisualTreeAttachmentEventArgs e) =>
        Dispatcher.UIThread.Post(SyncActivityBar, DispatcherPriority.Loaded);

    private void SyncActivityBar()
    {
        SyncActivityButton(HostsActivity, HostsPane);
        SyncActivityButton(LogsActivity, LogsPane);
        SyncActivityButton(AgentActivity, AgentPane);
    }

    private void SyncActivityButton(TKCode.Arc.Button button, DockPane pane)
    {
        var shown = IsPaneShown(pane);
        var active = shown && ReferenceEquals(Dock.ActivePane, pane);
        button.Classes.Set("pane-visible", shown);
        button.Classes.Set("pane-active", active);
        var status = active
            ? AppLangResourceKind.ActivePanel
            : (shown ? AppLangResourceKind.PanelShown : AppLangResourceKind.PanelHidden);
        AutomationProperties.SetItemStatus(button, AppLangResources.Get(status));
    }

    private void OnPaneActivityClick(object? sender, RoutedEventArgs e)
    {
        var pane = (DockPane)((TKCode.Arc.Button)sender!).CommandParameter!;
        var horizontalWidths = CaptureHorizontalSidebarWidths();

        if (pane.State != DockPaneState.AutoHidden && IsPaneShown(pane) && !Dock.IsLocked && pane.CanClose)
        {
            RememberPanePreferredSize(pane);
            Dock.Close(pane);
            if (IsHorizontalSidebar(pane))
            {
                horizontalWidths.Remove(pane);
                RestoreHorizontalSidebarWidths(horizontalWidths);
            }
            return;
        }

        if (Dock.Workspace.FindPane(pane.Id) is null)
        {
            Dock.Open(pane);
            if (pane.Group is { } openedGroup)
            {
                openedGroup.MinSize = GetDefaultMinSize(pane);
            }
            if (IsHorizontalSidebar(pane))
            {
                horizontalWidths[pane] = Math.Max(GetDefaultMinSize(pane), pane.PreferredSize);
                RestoreHorizontalSidebarWidths(horizontalWidths);
            }
        }

        Dock.Activate(pane);
    }

    private bool IsHorizontalSidebar(DockPane pane) =>
        ReferenceEquals(pane, HostsPane) || ReferenceEquals(pane, AgentPane);

    private double GetDefaultMinSize(DockPane pane)
    {
        if (ReferenceEquals(pane, HostsPane))
        {
            return 190;
        }
        if (ReferenceEquals(pane, AgentPane))
        {
            return 280;
        }
        return 96;
    }

    private void RememberPanePreferredSize(DockPane pane)
    {
        var extent = IsHorizontalSidebar(pane) ? pane.Bounds.Width : pane.Bounds.Height;
        if (extent > 0)
        {
            pane.PreferredSize = Math.Max(GetDefaultMinSize(pane), extent);
        }
    }

    private Dictionary<DockPane, double> CaptureHorizontalSidebarWidths()
    {
        var widths = new Dictionary<DockPane, double>();
        foreach (var sidebar in new[] { HostsPane, AgentPane })
        {
            if (IsPaneShown(sidebar) && sidebar.Bounds.Width > 0)
            {
                widths[sidebar] = Math.Max(GetDefaultMinSize(sidebar), sidebar.Bounds.Width);
            }
        }
        return widths;
    }

    private void RestoreHorizontalSidebarWidths(Dictionary<DockPane, double> targetWidths)
    {
        var totalWidth = Dock.Bounds.Width;
        if (totalWidth <= 0 || Dock.Workspace.Root is not DockSplit rootSplit ||
            rootSplit.Orientation != Orientation.Horizontal)
        {
            return;
        }

        // 将打开的左右侧栏按记录的像素宽重算权重，剩余空间全部归中间工作区，避免互挤变形。
        var centerNode = rootSplit.Children.FirstOrDefault(child =>
            !ReferenceEquals(child, HostsPane.Group) && !ReferenceEquals(child, AgentPane.Group));
        if (centerNode is null)
        {
            return;
        }

        const double MinCenterWidth = 320;
        var sidebarSum = 0d;
        var pending = new List<(DockNode Node, double Width)>();
        foreach (var (pane, width) in targetWidths)
        {
            if (pane.Group is { } group && ReferenceEquals(group.Parent, rootSplit))
            {
                pending.Add((group, width));
                sidebarSum += width;
            }
        }

        var maxSidebarBudget = Math.Max(0, totalWidth - MinCenterWidth);
        var scale = sidebarSum > maxSidebarBudget && sidebarSum > 0 ? maxSidebarBudget / sidebarSum : 1d;
        var assigned = 0d;
        foreach (var (node, width) in pending)
        {
            var share = width * scale / totalWidth * 100d;
            node.Size = share;
            assigned += share;
        }

        centerNode.Size = Math.Max(10d, 100d - assigned);
    }

    private async void OnOpenSettings(object? sender, RoutedEventArgs e)
    {
        var vm = (MainViewModel)DataContext!;
        var dialog = new GlobalSettingsWindow { DataContext = vm.CreateGlobalSettings() };
        if (await dialog.ShowDialog<bool>(DialogOwner))
        {
            Dock.LoadLayout(_declaredLayout);
        }
    }

    private Window DialogOwner => (Window)TopLevel.GetTopLevel(this)!;
}
