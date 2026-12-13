using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class AiModelManagerView : UserControl
{
    public AiModelManagerView() => InitializeComponent();

    private GlobalSettingsViewModel Settings => (GlobalSettingsViewModel)DataContext!;
    private GlobalSettingsWindow Host => (GlobalSettingsWindow)TopLevel.GetTopLevel(this)!;

    private async void OnBack(object? sender, RoutedEventArgs e) => await Host.BackToAiAsync();

    private void OnEditConnection(object? sender, RoutedEventArgs e) => Settings.Catalog.EditConnection();

    private async void OnAddService(object? sender, RoutedEventArgs e)
    {
        if (await Host.CanLeaveServiceAsync())
        {
            Settings.OpenServiceCommand.Execute(null);
        }
    }

    private void OnChooseService(object? sender, RoutedEventArgs e) => ServiceMenu.IsOpen = true;

    private async void OnSelectService(object? sender, RoutedEventArgs e)
    {
        ServiceMenu.IsOpen = false;
        var target = ((AiServiceRow)((Control)sender!).DataContext!).Profile;
        if (target.ServiceId != Settings.Ai.ServiceId && await Host.CanLeaveServiceAsync())
        {
            Settings.OpenServiceCommand.Execute(target);
        }
    }

    private void OnChooseDefault(object? sender, RoutedEventArgs e)
    {
        Settings.Ai.Directory.SearchDefault = string.Empty;
        DefaultMenu.IsOpen = true;
        DefaultSearch.Focus();
    }

    private void OnDefaultKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && DefaultOptions.SelectedItem is AiDefaultOption option)
        {
            Choose(option);
            e.Handled = true;
        }
    }

    private void OnSelectDefault(object? sender, TappedEventArgs e) => Choose((AiDefaultOption)((Control)sender!).DataContext!);

    private void Choose(AiDefaultOption option)
    {
        Settings.Ai.Directory.Choose(option);
        DefaultMenu.IsOpen = false;
        DefaultButton.Focus();
    }

    private void OnFavorite(object? sender, RoutedEventArgs e)
    {
        var item = (AiModelDraft)((Control)sender!).DataContext!;
        item.Favorite = !item.Favorite;
    }

    private async void OnModelAction(object? sender, MenuEntryClickedEventArgs e)
    {
        var service = Settings.Ai;
        service.Selected = (AiModelDraft)((Control)sender!).DataContext!;
        switch (e.Entry.CommandParameter)
        {
            case "Edit":
                service.SetStatus(null);
                await ModelDialog.ShowAsync(this);
                break;
            case "Up":
                service.MoveUpCommand.Execute(null);
                break;
            case "Down":
                service.MoveDownCommand.Execute(null);
                break;
            case "Remove":
                service.RemoveModelCommand.Execute(null);
                break;
        }
    }

    private async void OnManual(object? sender, RoutedEventArgs e)
    {
        ManualInput.Text = string.Empty;
        if (await ManualDialog.ShowAsync(this) is true && ManualInput.Text.HasValue())
        {
            var editor = Settings.Ai;
            editor.Model = ManualInput.Text;
            editor.AddModelCommand.Execute(null);
            editor.Directory.Query = string.Empty;
        }
    }

    private async void OnSave(object? sender, RoutedEventArgs e) => await Host.SaveServiceAsync();
}
