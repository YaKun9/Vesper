using Avalonia.Controls;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class AiCapabilitiesView : UserControl
{
    public AiCapabilitiesView()
    {
        InitializeComponent();
    }

    private async void OnVerify(object? sender, RoutedEventArgs args)
    {
        var editor = (AiSettingsEditor)DataContext!;
        var item = editor.Selected;
        var target = (string)((Control)sender!).Tag!;
        var action = AppLangResources.Get(AppLangResourceKind.CatalogVerify);
        if (await Dialog.ConfirmAsync(this, action, AppLangResources.Get(AppLangResourceKind.CatalogVerifyHint), action, AppLangResources.Get(AppLangResourceKind.Cancel)) &&
            editor == DataContext && item == editor.Selected && IsEffectivelyVisible && editor.VerifyCommand.CanExecute(target))
        {
            await editor.VerifyCommand.ExecuteAsync(target);
        }
    }
}
