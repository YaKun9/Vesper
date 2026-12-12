using Avalonia.Automation;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Settings;

namespace Vesper.Views;

public partial class MainWindow : ArcWindow
{
    public MainWindow()
    {
        InitializeComponent();
        Closing += (_, _) => WorkspaceView.CapturePendingLayout();
        AppSettings.Current.TrackWindow(this);
        // 等窗口打开后再访问原生 NSWindow，构造时平台句柄尚未就绪。
        Opened += (_, _) => MacPlatform.ApplyUnifiedTitleBar(this);
        WorkspaceView.PaneStatesChanged += SyncTitleBarPanes;
        SyncTitleBarPanes();
    }

    private static void SyncPaneButton(TKCode.Arc.Button button, (bool Shown, bool Active) state)
    {
        button.Classes.Set("pane-visible", state.Shown);
        button.Classes.Set("pane-active", state.Active);
        var status = state switch
        {
            { Active: true } => AppLangResourceKind.ActivePanel,
            { Shown: true } => AppLangResourceKind.PanelShown,
            _ => AppLangResourceKind.PanelHidden,
        };
        AutomationProperties.SetItemStatus(button, AppLangResources.Get(status));
    }

    private void SyncTitleBarPanes()
    {
        SyncPaneButton(HostsActivity, WorkspaceView.HostsPaneState);
        SyncPaneButton(LogsActivity, WorkspaceView.LogsPaneState);
        SyncPaneButton(AgentActivity, WorkspaceView.AgentPaneState);
    }

    private void OnToggleHostsPane(object? sender, RoutedEventArgs e) => WorkspaceView.ToggleHostsPane();

    private void OnToggleLogsPane(object? sender, RoutedEventArgs e) => WorkspaceView.ToggleLogsPane();

    private void OnToggleAgentPane(object? sender, RoutedEventArgs e) => WorkspaceView.ToggleAgentPane();

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => WorkspaceView.OpenSettings();
}
