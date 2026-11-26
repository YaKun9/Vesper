using System.Collections.Specialized;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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
    private readonly string _declaredLayout;
    private MainViewModel? _vm;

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
        }

        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.SessionManager.ActivationRequested += OnSessionActivationRequested;
            _vm.SessionManager.Logs.CollectionChanged += OnLogsCollectionChanged;
            if (_vm.SessionManager.ActiveSession is { } initial)
            {
                Dispatcher.UIThread.Post(() => OnSessionActivationRequested(initial), DispatcherPriority.Loaded);
            }
        }
    }

    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentDelta.Y > 0)
        {
            ChatScrollViewer.ScrollToEnd();
        }
    }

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
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _vm is not null)
        {
            if (_vm.SendAgentPromptCommand.CanExecute(null))
            {
                _vm.SendAgentPromptCommand.Execute(null);
                e.Handled = true;
            }
        }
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
        if (pane.State != DockPaneState.AutoHidden && IsPaneShown(pane) && !Dock.IsLocked && pane.CanClose)
        {
            Dock.Close(pane);
            return;
        }

        if (Dock.Workspace.FindPane(pane.Id) is null)
        {
            Dock.Open(pane);
        }

        Dock.Activate(pane);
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
