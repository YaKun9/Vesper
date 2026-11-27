using Avalonia.Interactivity;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class HostEditorWindow : ArcWindow
{
    public HostEditorWindow()
    {
        InitializeComponent();
    }

    private HostEditorViewModel ViewModel => (HostEditorViewModel)DataContext!;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ArcLanguage.Changed += OnLanguageChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        ArcLanguage.Changed -= OnLanguageChanged;
        base.OnClosed(e);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => ViewModel.RefreshLanguage();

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
