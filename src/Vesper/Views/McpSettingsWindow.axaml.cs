using Avalonia.Controls;
using Avalonia.Interactivity;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Services;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public partial class McpSettingsWindow : ArcWindow
{
    private readonly CancellationTokenSource _closed = new();

    public McpSettingsWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
        Closing += (_, e) => e.Cancel = ViewModel.Saving;
        Closed += (_, _) =>
        {
            _closed.Cancel();
            _closed.Dispose();
            ViewModel.Dispose();
        };
    }

    private McpSettingsViewModel ViewModel => (McpSettingsViewModel)DataContext!;

    internal static Task ShowAsync(Window owner, McpRegistry registry, McpSelection? selection = null)
    {
        return new McpSettingsWindow { DataContext = new McpSettingsViewModel(registry, selection) }.ShowDialog(owner);
    }

    private static string Describe(McpProfile profile)
    {
        if (profile.Transport == McpTransportKind.StreamableHttp)
        {
            var warning = new Uri(profile.Endpoint).Scheme == Uri.UriSchemeHttp ? $"\n{AppLangResources.Get(McpUnencrypted)}" : string.Empty;
            return $"{profile.Endpoint}\n\n{AppLangResources.Get(McpHttpWarning)}{warning}";
        }

        var args = string.Join('\n', profile.Arguments.Select((text, index) => $"  [{index + 1}]  {text}"));
        var program = $"{AppLangResources.Get(McpProgramPath)}\n{profile.Program}";
        var directory = $"{AppLangResources.Get(McpWorkDir)}\n{profile.WorkingDirectory}";
        var arguments = $"{AppLangResources.Get(McpArgumentList)}\n{args}";
        // 启动确认只展示变量名，不能将密钥的值回显到窗口。
        var environment = $"{AppLangResources.Get(McpEnvironment)}\n{string.Join(", ", profile.Variables.Keys)}";
        return $"{program}\n\n{directory}\n\n{arguments}\n\n{environment}\n\n{AppLangResources.Get(McpLaunchWarning)}";
    }

    private async void OnOpened(object? sender, EventArgs e) => await ViewModel.OpenAsync();

    private void OnAdd(object? sender, RoutedEventArgs e) => ViewModel.Edit(null);

    private void OnEdit(object? sender, RoutedEventArgs e) => ViewModel.Edit(ViewModel.Selected);

    private void OnCancel(object? sender, RoutedEventArgs e) => ViewModel.Cancel();

    private void OnAddVariable(object? sender, RoutedEventArgs e) => ViewModel.Editor!.Variables.Add(new McpVariable());

    private void OnRemoveVariable(object? sender, RoutedEventArgs e) => ViewModel.Editor!.Variables.Remove((McpVariable)((Control)sender!).DataContext!);

    private void OnSchema(object? sender, RoutedEventArgs e)
    {
        var tool = (McpToolChoice)((Control)sender!).DataContext!;
        tool.ShowSchema = !tool.ShowSchema;
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is { CanDisconnect: true } selected && ViewModel.Editor!.Edits(selected))
        {
            var action = AppLangResources.Get(Save);
            if (!await Dialog.ConfirmAsync(this, action, AppLangResources.Get(McpUpdateNotice), action, AppLangResources.Get(Cancel), isDanger: true))
            {
                return;
            }
        }
        await ViewModel.SaveAsync();
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        var server = ViewModel.Selected!;
        var action = AppLangResources.Get(Delete);
        if (await Dialog.ConfirmAsync(this, action, AppLangResources.Format(McpDeletePrompt, server.Name), action, AppLangResources.Get(Cancel), isDanger: true))
        {
            await ViewModel.DeleteAsync(server);
        }
    }

    private async void OnToggle(object? sender, RoutedEventArgs e) => await ViewModel.ToggleAsync(ViewModel.Selected!);

    private async void OnConnect(object? sender, RoutedEventArgs e)
    {
        var server = ViewModel.Selected!;
        var title = server.Profile.Transport == McpTransportKind.Stdio ? McpLaunchPrompt : McpOpenPrompt;
        var prompt = AppLangResources.Format(title, server.Name);
        var confirmed = await Dialog.ConfirmAsync(this, prompt, Describe(server.Profile), AppLangResources.Get(McpConnect), AppLangResources.Get(Cancel), isDanger: true);
        if (confirmed && IsVisible && server == ViewModel.Selected && server.CanConnect)
        {
            await server.ConnectAsync(_closed.Token);
        }
    }

    private async void OnDisconnect(object? sender, RoutedEventArgs e) => await ViewModel.Selected!.DisconnectAsync();

    private async void OnRefresh(object? sender, RoutedEventArgs e) => await ViewModel.Selected!.RefreshAsync(_closed.Token);
}
