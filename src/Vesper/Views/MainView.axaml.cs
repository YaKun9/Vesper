using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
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

/// <summary>
/// 主工作区视图 code-behind，承接依赖 Avalonia 视觉树、控件焦点、路由事件与 <see cref="DockLayout"/> 布局度量的纯视图交互，
/// 这些能力无法通过 MVVM 绑定表达，因此不放入 <see cref="MainViewModel"/>：
/// <list type="bullet">
/// <item><b>键盘隧道拦截与输入法兼容</b>：在 <see cref="RoutingStrategies.Tunnel"/> 阶段截获 <c>Enter</c>/<c>Tab</c>/<c>Up</c>/<c>Down</c>/<c>Escape</c> 驱动斜杠菜单导航与提交，并检查 <see cref="TextPresenter.PreeditText"/> 避免打断 IME 组字。</item>
/// <item><b>焦点与光标定位</b>：触发斜杠按钮或补全带参命令后直接控制 <c>AgentPromptInput</c> 的焦点、光标与选区起止点。</item>
/// <item><b>Dock 标签页与侧栏联动</b>：持久化/重置 Dock 布局，同步文档窗格与 <see cref="SessionManager.ActiveSession"/>（激活工具窗格时保留当前终端），并在开关左右侧栏时按像素宽重算 <see cref="DockSplit"/> 权重防止互挤。</item>
/// <item><b>流式聊天自动贴底与宿主弹窗</b>：在 <c>ScrollChanged</c> 中区分内容撑高与用户上滚；提供模态窗口宿主与剪贴板反馈。</item>
/// </list>
/// </summary>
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

        if (AppSettings.Current.DockLayout is { } saved)
        {
            Dock.LoadLayout(saved);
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
        AgentPromptInput.LostFocus += (_, _) => _vm?.DismissAgentSlashMenu();
        DataContextChanged += OnDataContextChanged;

        foreach (var pane in new[] { HostsPane, LogsPane, AgentPane })
        {
            pane.AttachedToVisualTree += OnActivityPaneVisualTreeChanged;
            pane.DetachedFromVisualTree += OnActivityPaneVisualTreeChanged;
        }
        SyncActivityBar();
    }

    public event Action? PaneStatesChanged;

    public (bool Shown, bool Active) HostsPaneState => GetPaneState(HostsPane);

    public (bool Shown, bool Active) LogsPaneState => GetPaneState(LogsPane);

    public (bool Shown, bool Active) AgentPaneState => GetPaneState(AgentPane);

    private Window DialogOwner => (Window)TopLevel.GetTopLevel(this)!;

    public void ToggleHostsPane() => TogglePane(HostsPane);

    public void ToggleLogsPane() => TogglePane(LogsPane);

    public void ToggleAgentPane() => TogglePane(AgentPane);

    public async void OpenSettings()
    {
        var vm = (MainViewModel)DataContext!;
        var dialog = new GlobalSettingsWindow { DataContext = vm.CreateGlobalSettings() };
        if (await dialog.ShowDialog<bool>(DialogOwner))
        {
            Dock.LoadLayout(_declaredLayout);
        }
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

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        SyncActivityBar();
        _vm?.RefreshAgentSlashLanguage();
        _vm?.HostList.RefreshLanguage();
    }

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
                // 等 DocumentsSource 生成文档窗格，否则 FindPane 可能找不到初始会话。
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
        if (e.Action == NotifyCollectionChangedAction.Reset || e.NewItems?.OfType<AgentChatMessage>().Any(message => message.IsUser) == true)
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
        // 流式输出会推远底部，不能仅凭新上限把它误判为用户主动上滚。
        var oldExtent = ChatScrollViewer.Extent.Height - e.ExtentDelta.Y;
        var oldViewport = ChatScrollViewer.Viewport.Height - e.ViewportDelta.Y;
        var oldMaximum = Math.Max(0, oldExtent - oldViewport);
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

        // 文档窗格可能只提供 DockId；激活工具窗格时保留原终端及其 AI 上下文。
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
        // 隧道阶段先处理补全和发送，但输入法正在组字时仍由输入法处理按键。
        if (e.Key is not (Key.Enter or Key.Tab or Key.Up or Key.Down or Key.Escape) ||
            _vm is not { } vm || e.KeyModifiers != KeyModifiers.None ||
            AgentPromptInput.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is { PreeditText.Length: > 0 })
        {
            return;
        }

        if (vm.IsAgentSlashMenuOpen)
        {
            switch (e.Key)
            {
                case Key.Up:
                case Key.Down:
                    var count = vm.AgentSlashSuggestions.Count;
                    var step = e.Key == Key.Up ? -1 : 1;
                    vm.SelectedAgentSlashIndex = (vm.SelectedAgentSlashIndex + step + count) % count;
                    e.Handled = true;
                    return;
                case Key.Tab:
                case Key.Enter:
                    var suggestion = vm.AgentSlashSuggestions[Math.Max(0, vm.SelectedAgentSlashIndex)];
                    ActivateAgentSlashSuggestion(vm, suggestion.Command, execute: e.Key == Key.Enter);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    vm.DismissAgentSlashMenu();
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (vm.SendAgentPromptCommand.CanExecute(null))
            {
                vm.SendAgentPromptCommand.Execute(null);
            }
        }
    }

    private void OnOpenAgentSlashMenu(object? sender, RoutedEventArgs e)
    {
        var vm = (MainViewModel)DataContext!;
        var alreadyHasPrefix = vm.AgentPrompt == "/";
        SetAgentPromptAndFocus(vm, "/");
        // 输入框原本已是 "/" 时赋值不会触发 OnAgentPromptChanged，需手动刷新以重新弹出菜单。
        if (alreadyHasPrefix)
        {
            vm.RefreshAgentSlashSuggestions();
        }
    }

    private void OnAgentSlashSuggestionClick(object? sender, RoutedEventArgs e)
    {
        var suggestion = (AgentSlashSuggestion)((Control)sender!).DataContext!;
        ActivateAgentSlashSuggestion((MainViewModel)DataContext!, suggestion.Command, execute: true);
    }

    private void ActivateAgentSlashSuggestion(MainViewModel vm, AgentSlashCommand command, bool execute)
    {
        if (execute && !command.RequiresArgument && !vm.RunAgentSlashCommand.CanExecute(command))
        {
            return;
        }

        SetAgentPromptAndFocus(vm, command.RequiresArgument ? command.Text + " " : command.Text);
        vm.DismissAgentSlashMenu();
        if (execute && !command.RequiresArgument)
        {
            vm.SendAgentPromptCommand.Execute(null);
        }
    }

    private void SetAgentPromptAndFocus(MainViewModel vm, string text)
    {
        vm.AgentPrompt = text;
        AgentPromptInput.Focus();
        // 同步收拢选区到末尾，避免 TextBox 重新获焦时全选刚写入的命令前缀导致继续输入被覆盖。
        AgentPromptInput.CaretIndex = text.Length;
        AgentPromptInput.SelectionStart = text.Length;
        AgentPromptInput.SelectionEnd = text.Length;
    }

    private void OnToggleNoticeDetail(object? sender, RoutedEventArgs e)
    {
        var message = (AgentChatMessage)((Control)sender!).DataContext!;
        message.IsNoticeExpanded = !message.IsNoticeExpanded;
    }

    private void OnToggleToolCalls(object? sender, RoutedEventArgs e)
    {
        var message = (AgentChatMessage)((Control)sender!).DataContext!;
        message.IsToolCallsExpanded = !message.IsToolCallsExpanded;
    }

    private async void OnCopyPendingApprovalCommand(object? sender, RoutedEventArgs e)
    {
        var button = (TKCode.Arc.Button)sender!;
        var command = _vm?.SessionManager.ActiveSession?.PendingApprovalCommand;
        if (command.IsEmpty() || button.Classes.Contains("copied") || TopLevel.GetTopLevel(button)?.Clipboard is not { } clipboard)
        {
            return;
        }

        await clipboard.SetTextAsync(command);
        button.Classes.Add("copied");
        DispatcherTimer.RunOnce(() => button.Classes.Remove("copied"), TimeSpan.FromSeconds(1.5));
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
        var dialog = new HostEditorWindow { DataContext = vm.CreateHostEditor(host) };
        var title = host is null ? AppLangResourceKind.AddHost : AppLangResourceKind.EditHost;
        dialog.Bind(Window.TitleProperty, new DynamicResourceExtension(AppLangResources.Key(title)));

        if (await dialog.ShowDialog<(HostProfile Host, bool ForceNewTab)?>(DialogOwner) is { } request)
        {
            await vm.ConnectHostAsync(request.Host, request.ForceNewTab);
        }
    }

    private (bool Shown, bool Active) GetPaneState(DockPane pane)
    {
        var shown = IsPaneShown(pane);
        return (shown, shown && ReferenceEquals(Dock.ActivePane, pane));
    }

    private bool IsPaneShown(DockPane pane)
    {
        return pane.IsAttachedToVisualTree() && pane.IsEffectivelyVisible && (pane.State != DockPaneState.AutoHidden || ReferenceEquals(Dock.ActivePane, pane));
    }

    private void OnActivityPaneVisualTreeChanged(object? sender, VisualTreeAttachmentEventArgs e)
    {
        // 停靠移动会触发一次脱离再附着；等布局更新后再读取窗格可见状态。
        Dispatcher.UIThread.Post(SyncActivityBar, DispatcherPriority.Loaded);
    }

    private void SyncActivityBar() => PaneStatesChanged?.Invoke();

    private void TogglePane(DockPane pane)
    {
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

    private bool IsHorizontalSidebar(DockPane pane) => ReferenceEquals(pane, HostsPane) || ReferenceEquals(pane, AgentPane);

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
        if (totalWidth <= 0 || Dock.Workspace.Root is not DockSplit rootSplit || rootSplit.Orientation != Orientation.Horizontal)
        {
            return;
        }

        // 将打开的左右侧栏按记录的像素宽重算权重，剩余空间全部归中间工作区，避免互挤变形。
        var centerNode = rootSplit.Children.FirstOrDefault(child => !ReferenceEquals(child, HostsPane.Group) && !ReferenceEquals(child, AgentPane.Group));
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
}
