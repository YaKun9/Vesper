using Avalonia.Controls;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Services;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public partial class AgentAccessSelector : UserControl
{
    public AgentAccessSelector() => InitializeComponent();

    private async void OnModeClicked(object? sender, MenuEntryClickedEventArgs e)
    {
        var vm = (MainViewModel)DataContext!;
        var manager = vm.SessionManager;
        if (e.Entry == ReadOnlyMode || e.Entry == StandardMode)
        {
            manager.Conversations.Current.TrySetAgentAccess(e.Entry == ReadOnlyMode ? AgentAccessMode.ReadOnly : AgentAccessMode.Standard);
            return;
        }
        if (e.Entry != FullMode || manager.CaptureFullAccess() is not { } request)
        {
            return;
        }
        if (vm.Composer.Unavailable(null) is { } reason)
        {
            vm.Composer.ShowError(reason);
            return;
        }

        var dialog = new FullAccessDialog { Title = AppLangResources.Format(ComposerGrantTitle, request.HostName) };
        if (await dialog.ShowAsync(this) is true && !manager.TryGrantFullAccess(request))
        {
            vm.Composer.ShowError(ComposerExpired);
        }
    }
}
