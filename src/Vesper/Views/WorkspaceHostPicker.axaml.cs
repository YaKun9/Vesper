using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Vesper.Services;
using Vesper.ViewModels;

namespace Vesper.Views;

/// <summary>选择和管理当前对话的目标。选择时不发起连接，连接和接管只由明确的操作触发。</summary>
public partial class WorkspaceHostPicker : UserControl
{
    private AgentConversation? _owner;
    private WorkspaceHost[] _hosts = [];

    public WorkspaceHostPicker()
    {
        InitializeComponent();
        Query.TextChanged += (_, _) => Filter();
        Menu.AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    private MainViewModel Main => (MainViewModel)DataContext!;
    private AiWorkspace Workspace => Main.Workspace;

    internal void Open()
    {
        _owner = Workspace.Current;
        _hosts = Workspace.GetHosts();
        Query.Text = string.Empty;
        Filter();
        Picker.Placement = Workspace.Active ? PlacementMode.TopEdgeAlignedLeft : PlacementMode.BottomEdgeAlignedRight;
        Picker.VerticalOffset = Workspace.Active ? -6 : 6;
        Picker.IsOpen = true;
        Query.Focus();
    }

    internal void Close() => Picker.IsOpen = false;

    private void OnOpen(object? sender, RoutedEventArgs e) => Open();

    private void Filter()
    {
        if (_owner is null)
        {
            return;
        }
        var query = Query.Text?.Trim() ?? string.Empty;
        var rows = query.IsEmpty() ? _hosts : [.. _hosts.Where(host => host.Matches(query))];
        Choices.ItemsSource = rows;
        Empty.IsVisible = rows.Length == 0;
    }

    private void OnChoose(object? sender, RoutedEventArgs e)
    {
        var host = (WorkspaceHost)((Control)sender!).DataContext!;
        if (_owner == Workspace.Current && _owner.CanChangeModel)
        {
            if (host.Binding is { Released: false } target)
            {
                target.IsSelected = !target.IsSelected;
            }
            else if (host.Profile is not null)
            {
                Workspace.ChooseConnection(host, null);
            }
            else
            {
                // 已删除或改址的配置可能仍有打开的终端。必须明确选择具体标签。
                OnMore(sender, e);
                return;
            }
        }
        Close();
    }

    private void OnMore(object? sender, RoutedEventArgs e)
    {
        var host = (WorkspaceHost)((Control)sender!).DataContext!;
        if (_owner != Workspace.Current || host.Binding is { Released: true })
        {
            Close();
            return;
        }
        Actions.Content = host;
    }

    private void OnConnection(object? sender, RoutedEventArgs e)
    {
        var choice = (WorkspaceConnection)((Control)sender!).DataContext!;
        if (_owner == Workspace.Current)
        {
            Workspace.ChooseConnection((WorkspaceHost)Actions.Content!, choice.Terminal);
        }
        Close();
    }

    private void OnBack(object? sender, RoutedEventArgs e)
    {
        Actions.Content = null;
        Query.Focus();
    }

    private async void OnAction(object? sender, RoutedEventArgs e)
    {
        var button = (Button)sender!;
        var target = (ConversationTarget)button.DataContext!;
        Close();
        if (target.Released || target.Owner != Workspace.Current)
        {
            return;
        }

        switch (button.CommandParameter)
        {
            case "Alias" when target.Owner.CanChangeModel:
                AliasInput.Text = target.Alias;
                AliasInput.Placeholder = target.Terminal.HostName;
                if (await AliasDialog.ShowAsync(this) is true && target.Owner == Workspace.Current && !target.Released)
                {
                    target.Alias = AliasInput.Text ?? string.Empty;
                }
                break;
            case "Connect":
                await Workspace.ConnectAsync(target);
                break;
            case "Disconnect" when target.Terminal.CanDisconnect:
                target.Terminal.Disconnect();
                break;
            case "Takeover" when target.Terminal.IsConnected && !target.Manual:
                await this.FindAncestorOfType<MainView>()!.ConfirmTakeoverAsync(target);
                break;
            case "Release" when target.Manual:
                Main.Conversations.SetManual(target.Terminal, false);
                break;
            case "Remove" when target.Owner.CanChangeModel:
                target.Owner.Targets.Remove(target);
                break;
        }
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (Actions.Content is not null)
            {
                OnBack(sender, e);
            }
            else
            {
                Close();
            }
            e.Handled = true;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _owner = null;
        _hosts = [];
        Choices.ItemsSource = null;
        Actions.Content = null;
    }
}
