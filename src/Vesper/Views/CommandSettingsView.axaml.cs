using Avalonia.Controls;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class CommandSettingsView : UserControl
{
    public CommandSettingsView() => InitializeComponent();

    private void OnBack(object? sender, RoutedEventArgs e)
    {
        var window = (GlobalSettingsWindow)TopLevel.GetTopLevel(this)!;
        ((GlobalSettingsViewModel)window.DataContext!).SelectSectionCommand.Execute(SettingsSection.Ai);
    }

    private async void OnReload(object? sender, RoutedEventArgs e)
    {
        var editor = (CommandSettingsEditor)DataContext!;
        var action = AppLangResources.Get(AppLangResourceKind.SlashReload);
        var notice = AppLangResources.Get(AppLangResourceKind.SlashDiscard);
        if (!editor.IsDirty || await Dialog.ConfirmAsync((Window)TopLevel.GetTopLevel(this)!, action, notice, action, AppLangResources.Get(AppLangResourceKind.Cancel), isDanger: true))
        {
            editor.Reload();
        }
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        var editor = (CommandSettingsEditor)DataContext!;
        var selected = editor.Selected!;
        var action = AppLangResources.Get(AppLangResourceKind.Delete);
        var notice = AppLangResources.Format(AppLangResourceKind.SlashDeleteNotice, selected.Label);
        if (await Dialog.ConfirmAsync((Window)TopLevel.GetTopLevel(this)!, action, notice, action, AppLangResources.Get(AppLangResourceKind.Cancel), isDanger: true))
        {
            editor.Remove(selected);
        }
    }
}
