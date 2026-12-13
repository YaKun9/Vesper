using Avalonia.Controls;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Services;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class MigrationDialog : Dialog
{
    private ConversationTarget[] _pair = [];
    private MigrationRehearsal _rehearsal = null!;

    public MigrationDialog() => InitializeComponent();

    internal static async Task RequestAsync(Control owner, MainViewModel main)
    {
        var draft = main.Composer.Draft;
        var text = draft.Text;
        // 弹窗期间可能切换会话或编辑原草稿，只回填发起本次迁移的未修改草稿。
        if (await ConfigureAsync(owner, main) && main == owner.DataContext && draft == main.Composer.Draft && draft.Text == text)
        {
            AgentSlashCommands.RecordUse(AgentSlashCommands.Migrate);
            main.Composer.Prompt = AppLangResources.Get(AppLangResourceKind.MigrationRequest);
            main.Composer.SelectText(main.Composer.Prompt.Length, main.Composer.Prompt.Length);
        }
    }

    internal static void Leave(MainViewModel main)
    {
        var plan = main.Conversations.Current.Plan;
        if (plan.CanChange)
        {
            plan.ExitMigration();
            if (main.Composer.Prompt == AppLangResources.Get(AppLangResourceKind.MigrationRequest))
            {
                main.Composer.Prompt = string.Empty;
            }
            main.Composer.ShowError(null);
            main.RefreshAgentCommands();
        }
    }

    internal static async Task<bool> ConfigureAsync(Control owner, MainViewModel main)
    {
        var chat = main.Conversations.Current;
        var plan = chat.Plan;
        if (!plan.Migration.HasPair)
        {
            main.Composer.ShowError(AppLangResourceKind.MigrationPickTargets);
            return false;
        }
        var selected = chat.Targets.Selected;
        var dialog = new MigrationDialog();
        dialog.Prepare(chat);
        if (await dialog.ShowAsync(owner) is not true || main.Conversations.Current != chat || !plan.CanChange || chat.Targets.Selected != selected)
        {
            return false;
        }
        var rehearsal = plan.Migration;
        rehearsal.Source = dialog._pair[0];
        rehearsal.Destination = dialog._pair[1];
        rehearsal.Scope = dialog.Scope.Text!.Trim();
        // 角色、范围或连接一旦变化，旧盘点不能支撑这次勾选。
        rehearsal.BackupChecked = rehearsal.HasInventory && dialog.Backup.IsChecked == true;
        rehearsal.IncrementChecked = rehearsal.CanCompare && dialog.Increment.IsChecked == true;
        plan.SetStage(WorkStage.Migration);
        main.Composer.ShowError(null);
        main.RefreshAgentCommands();
        return true;
    }

    private void Prepare(AgentConversation chat)
    {
        _rehearsal = chat.Plan.Migration;
        _pair = [.. chat.Targets.Selected];
        if (_pair[1] == _rehearsal.Source)
        {
            Array.Reverse(_pair);
        }
        Scope.Text = _rehearsal.Scope;
        Scope.TextChanged += (_, _) => Refresh();
        Backup.IsChecked = _rehearsal.BackupChecked;
        Increment.IsChecked = _rehearsal.IncrementChecked;
        Backup.IsCheckedChanged += (_, _) =>
        {
            if (Backup.IsChecked != true)
            {
                Increment.IsChecked = false;
            }
        };
        Refresh();
    }

    private void OnSwap(object? sender, RoutedEventArgs e)
    {
        Array.Reverse(_pair);
        Refresh();
    }

    private void Refresh()
    {
        SourceHost.Text = _pair[0].Summary;
        DestinationHost.Text = _pair[1].Summary;
        Checks.IsVisible = _rehearsal.HasInventory && _rehearsal.Source == _pair[0] && _rehearsal.Scope == Scope.Text?.Trim();
        Apply.IsEnabled = Scope.Text.HasValue();
    }
}
