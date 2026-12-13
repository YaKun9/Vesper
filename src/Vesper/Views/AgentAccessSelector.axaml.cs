using Avalonia.Controls;
using Avalonia.LogicalTree;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public partial class AgentAccessSelector : UserControl
{
    public AgentAccessSelector() => InitializeComponent();

    private async void OnModeClicked(object? sender, MenuEntryClickedEventArgs e)
    {
        if (DataContext is not ConversationTarget binding || binding.Released)
        {
            return;
        }
        var manager = binding.Owner.Manager;
        if (binding.Owner != manager.Current)
        {
            return;
        }
        if (e.Entry == ReadOnlyMode || e.Entry == StandardMode)
        {
            binding.Owner.TrySetAgentAccess(binding, e.Entry == ReadOnlyMode ? AgentAccessMode.ReadOnly : AgentAccessMode.Standard);
            return;
        }
        if (e.Entry != FullMode || manager.CaptureFullAccess(binding) is not { } request)
        {
            return;
        }
        var dialog = new FullAccessDialog { Title = AppLangResources.Format(ComposerGrantTitle, request.HostName) };
        // 多主机权限菜单位于弹层内。确认框必须挂在主窗口，避免被主机列表裁剪。
        var picker = this.FindLogicalAncestorOfType<WorkspaceHostPicker>();
        picker?.Close();
        if (await dialog.ShowAsync((Control?)picker ?? this) is true && !manager.TryGrantFullAccess(request))
        {
            binding.Owner.ChatMessages.Add(AgentChatMessage.CreateNotice(AppLangResources.Get(ComposerExpired)));
        }
    }
}
