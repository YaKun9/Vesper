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
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Localization;
using TKCode.Terminal.Avalonia;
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
/// <item><b>焦点与光标定位</b>：切换草稿或补全指令后同步 <c>AgentPromptInput</c> 的焦点、光标与选区起止点。</item>
/// <item><b>Dock 标签页与侧栏联动</b>：持久化/重置 Dock 布局，同步文档窗格与 <see cref="SessionManager.ActiveSession"/>（激活工具窗格时保留当前终端），并在开关左右侧栏时按像素宽重算 <see cref="DockSplit"/> 权重防止互挤。</item>
/// <item><b>流式聊天自动贴底与宿主弹窗</b>：在 <c>ScrollChanged</c> 中区分内容撑高与用户上滚；提供模态窗口宿主与剪贴板反馈。</item>
/// </list>
/// </summary>
public partial class MainView : UserControl
{
    private readonly ChatViewport _chat;
    private readonly AgentComposerInput _composerInput;
    private readonly string _declaredLayout;
    private readonly DispatcherTimer _layoutTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _logScrollQueued;
    private MainViewModel? _vm;
    private AiWorkspacePanel? _workspacePanel;

    public MainView()
    {
        InitializeComponent();
        _declaredLayout = Dock.SaveLayout();

        if (AppSettings.Current.DockLayout is { } saved)
        {
            Dock.LoadLayout(saved);
            RestorePaneMinimums();
        }

        _layoutTimer.Tick += (_, _) => CapturePendingLayout();
        Dock.LayoutChanged += (_, e) =>
        {
            if (e.Kind == DockLayoutChangeKind.Load)
            {
                RestorePaneMinimums();
            }
            SyncActivityBar();
            _layoutTimer.Stop();
            _layoutTimer.Start();
        };

        Dock.ActivePaneChanged += OnDockActivePaneChanged;
        _chat = new ChatViewport(ChatScrollViewer, ChatJumpToBottom);
        _composerInput = new AgentComposerInput(AgentPromptInput, AgentComposer);
        ApprovalActions.AddHandler(PointerPressedEvent, OnApprovalPressed, RoutingStrategies.Tunnel);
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
            vm.Workspace.ResetLayout();
            Dock.LoadLayout(_declaredLayout);
        }
    }

    internal void FocusPrompt() => AgentPromptInput.Focus();

    internal async Task ConfirmTakeoverAsync(ConversationTarget target)
    {
        var connection = target.Terminal.InputConnectionId;
        var hint = AppLangResources.Get(AppLangResourceKind.WorkspaceTakeoverHint);
        var action = AppLangResources.Get(AppLangResourceKind.WorkspaceTakeover);
        var confirmed = await Dialog.ConfirmAsync(this, target.Summary, hint, action, AppLangResources.Get(AppLangResourceKind.Cancel));
        // 用户确认期间可能重连，不能把对旧连接的确认用于新连接。
        if (confirmed && connection == target.Terminal.InputConnectionId && !target.Manual)
        {
            await _vm!.Workspace.TakeOverAsync(target);
        }
    }

    internal async Task ClearConversationAsync()
    {
        var vm = _vm!.Composer;
        var draft = vm.Draft;
        if (draft.HasAttachments)
        {
            var title = AppLangResources.Get(AppLangResourceKind.ComposerClearTitle);
            var action = AppLangResources.Get(AppLangResourceKind.ComposerClearConfirm);
            if (!await Dialog.ConfirmAsync(this, title, vm.Target, action, AppLangResources.Get(AppLangResourceKind.Cancel), isDanger: true) || draft != vm.Draft)
            {
                return;
            }
        }
        vm.ClearChat();
    }

    internal async Task ShowHandoffAsync()
    {
        var main = _vm!;
        var conversation = main.Conversations.Current;
        if (conversation.Settings is not { } settings)
        {
            main.Composer.ShowError(AppLangResourceKind.ChooseChatModel);
            return;
        }
        var recipient = main.Composer.Destination;
        var dialog = new ConversationHandoff { DataContext = main };
        dialog.Prepare(conversation, settings);
        if (await dialog.ShowDialog<string?>(DialogOwner) is not { } material)
        {
            return;
        }
        if (recipient != main.Composer.Destination || !conversation.CanChangeModel)
        {
            main.Composer.ShowError(AppLangResourceKind.HandoffChanged);
            return;
        }
        main.Composer.SetHandoff(material);
        FocusPrompt();
    }

    internal void CapturePendingLayout()
    {
        if (_layoutTimer.IsEnabled)
        {
            _layoutTimer.Stop();
            AppSettings.Current.DockLayout = Dock.SaveLayout();
            AppSettings.Current.TrySavePreferences();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ArcLanguage.Changed += OnLanguageChanged;
        AgentSlashCommands.Changed += OnCommandsChanged;
        SyncActivityBar();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CapturePendingLayout();
        ArcLanguage.Changed -= OnLanguageChanged;
        AgentSlashCommands.Changed -= OnCommandsChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        SyncActivityBar();
        _vm?.Conversations.Current.RefreshLanguage();
        _vm?.Composer.RefreshLanguage();
        _vm?.Workspace.RefreshLanguage();
        _vm?.HostList.RefreshLanguage();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.SessionManager.ActivationRequested -= OnSessionActivationRequested;
            _vm.SessionManager.Logs.CollectionChanged -= OnLogsCollectionChanged;
            _vm.Conversations.PropertyChanged -= OnConversationManagerPropertyChanged;
            _vm.Workspace.PropertyChanged -= OnModeChanged;
            _vm.Composer.MigrationRequested -= OnMigrationRequested;
        }

        _vm = DataContext as MainViewModel;
        _composerInput.Bind(_vm?.Composer);
        if (_vm is not null)
        {
            _vm.SessionManager.ActivationRequested += OnSessionActivationRequested;
            _vm.SessionManager.Logs.CollectionChanged += OnLogsCollectionChanged;
            _vm.Conversations.PropertyChanged += OnConversationManagerPropertyChanged;
            _vm.Workspace.PropertyChanged += OnModeChanged;
            _vm.Composer.MigrationRequested += OnMigrationRequested;
            SyncMode();
            if (_vm.SessionManager.ActiveSession is { } initial)
            {
                // 等 DocumentsSource 生成文档窗格，否则 FindPane 可能找不到初始会话。
                Dispatcher.UIThread.Post(() => OnSessionActivationRequested(initial), DispatcherPriority.Loaded);
            }
        }
        SyncChatSession();
    }

    private void OnResume(object? sender, RoutedEventArgs e) => _vm!.Workspace.Resume(_vm.Conversations.Current);

    private async void OnEditMigration(object? sender, RoutedEventArgs e) => await MigrationDialog.ConfigureAsync(this, _vm!);

    private void OnLeaveMigration(object? sender, RoutedEventArgs e) => MigrationDialog.Leave(_vm!);

    private async void OnMigrationRequested() => await MigrationDialog.RequestAsync(this, _vm!);

    private void OnModeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AiWorkspace.Active))
        {
            SyncMode();
        }
    }

    private void SyncMode()
    {
        if (_vm!.Workspace.Active && _workspacePanel is null)
        {
            _workspacePanel = new AiWorkspacePanel();
            WorkspaceLayout.Child = _workspacePanel;
        }
        var target = _vm.Workspace.Active ? _workspacePanel!.ChatHost : SidebarChatHost;
        _chat.MoveTo(target, ChatSurface, AgentPromptInput, _vm);
    }

    private void OnConversationManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentConversationManager.Current))
        {
            SyncChatSession();
        }
    }

    private void SyncChatSession() => _chat.Bind(_vm?.Conversations.Current);

    private void OnChatJumpToBottom(object? sender, RoutedEventArgs e) => _chat.FollowToEnd();

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
        {
            QueueLogScroll();
        }
    }

    private void QueueLogScroll()
    {
        if (_logScrollQueued)
        {
            return;
        }
        _logScrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _logScrollQueued = false;
            if (LogsScrollViewer.IsEffectivelyVisible && LogsScrollViewer.IsAttachedToVisualTree())
            {
                LogsScrollViewer.ScrollToEnd();
            }
        }, DispatcherPriority.Background);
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

    private void OnEditPrompt(object? sender, MenuEntryClickedEventArgs e)
    {
        FocusPrompt();
        if (e.Entry == PromptPaste)
        {
            AgentPromptInput.Paste();
        }
        else if (e.Entry == PromptCopy)
        {
            AgentPromptInput.Copy();
        }
        else if (e.Entry == PromptCut)
        {
            AgentPromptInput.Cut();
        }
        else if (e.Entry == PromptSelectAll)
        {
            AgentPromptInput.SelectAll();
        }
    }

    private void OnCommandsChanged() => _vm?.Composer.Menu.Refresh();

    private void OnAgentSlashSuggestionClick(object? sender, RoutedEventArgs e)
    {
        var suggestion = (AgentMenuEntry)((Control)sender!).DataContext!;
        _vm!.Composer.Menu.Complete(suggestion);
    }

    private async void OnManageConversations(object? sender, RoutedEventArgs e) => await ConversationLibrary.ShowAsync(DialogOwner, _vm!);

    private void OnNewConversation(object? sender, RoutedEventArgs e)
    {
        var manager = _vm!.Conversations;
        manager.New(_vm!.Workspace.Active || manager.Current.Terminal?.HasTerminal != true ? null : manager.Current.Terminal);
        FocusPrompt();
    }

    private async void OnEarlier(object? sender, RoutedEventArgs e)
    {
        var conversation = _vm!.Conversations.Current;
        try
        {
            await conversation.Records.LoadEarlierAsync();
        }
        catch (Exception ex)
        {
            conversation.ChatMessages.Add(AgentChatMessage.CreateNotice(SensitiveDataRedactor.Redact(ex.Message)));
        }
    }

    private void OnRemoveHandoff(object? sender, RoutedEventArgs e) => _vm!.Composer.SetHandoff(null);

    private async void OnHandoff(object? sender, RoutedEventArgs e) => await ShowHandoffAsync();

    private async void OnClearChat(object? sender, RoutedEventArgs e) => await ClearConversationAsync();

    private async void OnPickImages(object? sender, RoutedEventArgs e) => await _composerInput.PickAsync();

    private async void OnPreviewImage(object? sender, RoutedEventArgs e) => await _composerInput.PreviewAsync((AgentImage)((Control)sender!).DataContext!);

    private void OnRemoveImage(object? sender, RoutedEventArgs e) => _vm!.Composer.Images.Remove((AgentImage)((Control)sender!).DataContext!);

    private void OnDismissImageError(object? sender, RoutedEventArgs e) => _vm!.Composer.Images.DismissError();

    private async void OnRetryConnection(object? sender, RoutedEventArgs e) => await _vm!.Composer.RetryAsync((AgentChatMessage)((Control)sender!).DataContext!);

    private void OnRestoreImages(object? sender, RoutedEventArgs e) => _vm!.Composer.Restore((AgentChatMessage)((Control)sender!).DataContext!);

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

    private void OnApprovalPressed(object? sender, PointerPressedEventArgs e)
    {
        // 同一位置会换成下一项。双击的第二次按下不能替下一条命令做决定。
        if (e.ClickCount > 1 && _vm?.Conversations.Current?.PendingApproval is { Number: > 1 })
        {
            e.Handled = true;
        }
    }

    private async void OnCopyPendingApprovalCommand(object? sender, RoutedEventArgs e)
    {
        var button = (TKCode.Arc.Button)sender!;
        var command = _vm?.Conversations.Current?.PendingApprovalCommand;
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
        if (ReferenceEquals(sender, LogsPane) && LogsPane.IsAttachedToVisualTree())
        {
            QueueLogScroll();
        }
    }

    private void SyncActivityBar() => PaneStatesChanged?.Invoke();

    private void TogglePane(DockPane pane)
    {
        // Arc 合并只剩一个子项的分隔区时会临时摘挂终端，保留开关前的键盘输入目标。
        var input = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as TerminalView;
        TogglePaneCore(pane);
        Dock.UpdateLayout();
        if (input is { IsFocused: false, IsEffectivelyVisible: true })
        {
            input.Focus();
        }
    }

    private void TogglePaneCore(DockPane pane)
    {
        var horizontalWidths = CaptureHorizontalSidebarWidths();

        if (pane.State != DockPaneState.AutoHidden && IsPaneShown(pane) && !Dock.IsLocked && pane.CanClose)
        {
            pane.PreferredSize = MeasurePaneExtent(pane);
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
            // 日志回到文档下方，不能在整个工作区底部插一行而改变左右栏的父级。
            Dock.Open(pane, ReferenceEquals(pane, LogsPane) ? DockTarget.DocumentArea(DockPosition.Bottom) : null);
            var group = pane.Group!;
            group.MinSize = GetDefaultMinSize(pane);
            if (IsHorizontalSidebar(pane))
            {
                horizontalWidths[pane] = Math.Max(group.MinSize, pane.PreferredSize);
                RestoreHorizontalSidebarWidths(horizontalWidths);
            }
            else if (group.Parent is DockSplit split)
            {
                RestoreLogHeight(group, split);
            }
        }

        Dock.Activate(pane);
    }

    private bool IsHorizontalSidebar(DockPane pane) => ReferenceEquals(pane, HostsPane) || ReferenceEquals(pane, AgentPane);

    private void RestoreLogHeight(DockGroup group, DockSplit split)
    {
        // DockTarget.DocumentArea(Bottom) 把新组插在唯一文档区下方。上方另有工具面板时，
        // 保留它在插入新间隙前的实际高度，只将文档区和日志能共用的空间重新分配。
        var area = split.Children.OfType<DockDocumentArea>().Single();
        var height = GetSplitSpace(split, out var gap);
        var total = split.Children.Sum(child => child.Size);
        var pixelsPerShare = (height + gap) / total;
        var occupied = (total - group.Size - area.Size) * pixelsPerShare;
        var room = Math.Max(area.MinSize + group.MinSize, height - occupied);
        var requested = Math.Min(LogsPane.PreferredSize, room - area.MinSize);
        group.Size = requested / pixelsPerShare;
        area.Size = (room - requested) / pixelsPerShare;
    }

    private void RestorePaneMinimums()
    {
        // Arc 1.3.3 的布局 JSON 只保留组权重，不含 XAML 声明的 MinSize。
        foreach (var pane in new[] { HostsPane, AgentPane, LogsPane })
        {
            // 左右栏的最小宽度不能用于用户拖到上方的面板高度。
            if (pane.Group is { Parent: DockSplit split } group && (split.Orientation == Orientation.Horizontal) == IsHorizontalSidebar(pane))
            {
                group.MinSize = group.Panes.Where(item => IsHorizontalSidebar(item) == IsHorizontalSidebar(pane)).Max(GetDefaultMinSize);
            }
        }
    }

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

    private double MeasurePaneExtent(DockPane pane)
    {
        // 记录包含标签和边框的整块面板。浮动窗口没有分隔面板，刚打开未布局的窗格沿用上次测量。
        var bounds = pane.FindAncestorOfType<ResizablePanel>()?.Bounds ?? pane.Bounds;
        var extent = IsHorizontalSidebar(pane) ? bounds.Width : bounds.Height;
        return Math.Max(GetDefaultMinSize(pane), extent > 0 ? extent : pane.PreferredSize);
    }

    private double GetSplitSpace(DockSplit split, out double gap)
    {
        // Arc 按工作区内容尺寸扣除分隔间隙后再分配权重，直接使用 Dock.Bounds 会让侧栏逐次缩小。
        var host = Dock.GetVisualDescendants().OfType<Panel>().First(panel => panel.Name == DockLayout.HostPart);
        gap = (double)Dock.FindResource(Dock.ActualThemeVariant, DockLayoutTokens.Key(DockLayoutTokenKind.Gap))!;
        var extent = split.Orientation == Orientation.Horizontal ? host.Bounds.Width : host.Bounds.Height;
        return extent - gap * (split.Children.Count - 1);
    }

    private Dictionary<DockPane, double> CaptureHorizontalSidebarWidths()
    {
        var widths = new Dictionary<DockPane, double>();
        foreach (var sidebar in new[] { HostsPane, AgentPane })
        {
            if (IsPaneShown(sidebar))
            {
                widths[sidebar] = MeasurePaneExtent(sidebar);
            }
        }
        return widths;
    }

    private void RestoreHorizontalSidebarWidths(Dictionary<DockPane, double> targetWidths)
    {
        if (Dock.Workspace.Root is not DockSplit { Orientation: Orientation.Horizontal } rootSplit)
        {
            return;
        }
        var totalWidth = GetSplitSpace(rootSplit, out _);
        if (totalWidth <= 0)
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
