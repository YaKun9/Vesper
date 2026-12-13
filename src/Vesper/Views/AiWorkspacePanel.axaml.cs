using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Vesper.ViewModels;

namespace Vesper.Views;

/// <summary>第一次切换到 AI 工作区才创建对话列表。</summary>
public partial class AiWorkspacePanel : UserControl
{
    public AiWorkspacePanel()
    {
        InitializeComponent();
        SearchRow.AddHandler(KeyDownEvent, OnSearchKey, RoutingStrategies.Tunnel);
    }

    internal Border ChatHost => WorkspaceChatHost;

    private MainView Host => this.FindAncestorOfType<MainView>()!;
    private AiWorkspace Workspace => ((MainViewModel)DataContext!).Workspace;

    private void OnSettings(object? sender, RoutedEventArgs e) => Host.OpenSettings();

    private void OnNewChat(object? sender, RoutedEventArgs e)
    {
        DismissSearch();
        Workspace.NewCommand.Execute(null);
        Host.FocusPrompt();
    }

    private void OnSearch(object? sender, RoutedEventArgs e)
    {
        SearchRow.IsVisible = true;
        Query.Focus();
    }

    private void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DismissSearch();
            e.Handled = true;
        }
    }

    private void OnDismiss(object? sender, RoutedEventArgs e) => DismissSearch();

    private void DismissSearch()
    {
        Workspace.Filter = string.Empty;
        SearchRow.IsVisible = false;
    }
}
