using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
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

    private void OnSelectGroup(object? sender, MenuEntryClickedEventArgs e) => ViewModel.Group = (string)e.Item!;

    private async void OnSelectPrivateKeyFile(object? sender, RoutedEventArgs e)
    {
        var button = (Button)sender!;
        if (!button.IsEnabled)
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            await SelectPrivateKeyFileAsync();
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async Task SelectPrivateKeyFileAsync()
    {
        ViewModel.PrivateKeyPickerErrorKind = null;
        var options = new FilePickerOpenOptions
        {
            Title = AppLangResources.Get(AppLangResourceKind.SelectPrivateKeyFile),
            AllowMultiple = false,
        };

        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await StorageProvider.OpenFilePickerAsync(options);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLogFile.Current.Write("Hosts", "Failed to open the private key file picker.", LogLevel.Error, ex);
            ViewModel.PrivateKeyPickerErrorKind = AppLangResourceKind.PrivateKeyPickerFailed;
            return;
        }

        if (files.Count == 0)
        {
            return;
        }

        using var file = files[0];
        if (file.TryGetLocalPath() is not { } path)
        {
            ViewModel.PrivateKeyPickerErrorKind = AppLangResourceKind.PrivateKeyLocalPathUnavailable;
            return;
        }

        ViewModel.PrivateKeyPath = path;
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Save() is not null)
        {
            Close();
        }
    }

    private void OnDelete(object? sender, MenuEntryClickedEventArgs e)
    {
        if (ViewModel.Delete())
        {
            Close();
        }
    }

    private void OnConnect(object? sender, RoutedEventArgs e) => Connect(forceNewTab: false);

    private void OnConnectInNewTab(object? sender, MenuEntryClickedEventArgs e) => Connect(forceNewTab: true);

    private void Connect(bool forceNewTab)
    {
        if (ViewModel.Save() is { } host)
        {
            Close((host, forceNewTab));
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
