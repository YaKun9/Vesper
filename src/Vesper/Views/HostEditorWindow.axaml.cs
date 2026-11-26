using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class HostEditorWindow : ArcWindow
{
    private HostEditorViewModel ViewModel => (HostEditorViewModel)DataContext!;

    public HostEditorWindow()
    {
        InitializeComponent();
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Save() is not null)
        {
            Close();
        }
    }

    private void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Delete())
        {
            Close();
        }
    }

    private void OnConnect(object? sender, RoutedEventArgs e) => Connect(forceNewTab: false);

    private void OnConnectInNewTab(object? sender, RoutedEventArgs e) => Connect(forceNewTab: true);

    private void Connect(bool forceNewTab)
    {
        if (ViewModel.Save() is { } host)
        {
            Close((host, forceNewTab));
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
