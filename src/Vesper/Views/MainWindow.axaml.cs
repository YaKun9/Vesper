using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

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

    private async void OnWaiting(object? sender, RoutedEventArgs e) => await ConversationLibrary.ShowAsync(this, (MainViewModel)DataContext!);

    private async void OnChatAction(object? sender, MenuEntryClickedEventArgs e)
    {
        var main = (MainViewModel)DataContext!;
        if (e.Entry == LibraryAction)
        {
            await ConversationLibrary.ShowAsync(this, main);
        }
        else if (e.Entry == McpAction)
        {
            await McpSettingsWindow.ShowAsync(this, main.Conversations.Mcp, main.Conversations.Current.Mcp);
        }
        else if (e.Entry == TransferAction && main.Conversations.Current.CanChangeModel)
        {
            await WorkspaceView.ShowHandoffAsync();
        }
        else if (e.Entry == PauseAction && main.Workspace.Current.Plan.CanPause)
        {
            main.Workspace.Current.Plan.Pause();
            main.RefreshAgentCommands();
        }
        else if (e.Entry == EndAction && main.Workspace.Current.Plan.HasTask)
        {
            main.Workspace.EndCommand.Execute(null);
        }
        else if (e.Entry == ResetAction && !main.Conversations.Current.IsAgentBusy)
        {
            await WorkspaceView.ClearConversationAsync();
        }
    }

    private void OnTerminalMenu(object? sender, RoutedEventArgs e) => TakeoverMenu.IsOpen = true;

    private async void OnTakeover(object? sender, RoutedEventArgs e)
    {
        TakeoverMenu.IsOpen = false;
        await WorkspaceView.ConfirmTakeoverAsync((ConversationTarget)((Control)sender!).DataContext!);
    }

    private void OnToggleHostsPane(object? sender, RoutedEventArgs e) => WorkspaceView.ToggleHostsPane();

    private void OnToggleLogsPane(object? sender, RoutedEventArgs e) => WorkspaceView.ToggleLogsPane();

    private void OnToggleAgentPane(object? sender, RoutedEventArgs e) => WorkspaceView.ToggleAgentPane();

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => WorkspaceView.OpenSettings();
}
