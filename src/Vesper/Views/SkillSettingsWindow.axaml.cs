using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TKCode.Arc;
using Vesper.Localization;
using Vesper.Skills;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public partial class SkillSettingsWindow : ArcWindow
{
    public SkillSettingsWindow()
    {
        InitializeComponent();
        Enabled.Click += OnToggle;
        Closing += (_, e) => e.Cancel = Editor.Busy;
    }

    private SkillSettingsEditor Editor => (SkillSettingsEditor)DataContext!;

    internal static Task ShowAsync(Window owner, SkillCatalog catalog) => new SkillSettingsWindow { DataContext = new SkillSettingsEditor(catalog) }.ShowDialog(owner);

    private void OnReload(object? sender, RoutedEventArgs e)
    {
        Editor.Catalog.Reload();
        Editor.Refresh();
    }

    private async void OnImport(object? sender, RoutedEventArgs e) => await ImportAsync(null);

    private async void OnUpdate(object? sender, RoutedEventArgs e) => await ImportAsync(Editor.Selected!);

    private async void OnToggle(object? sender, RoutedEventArgs e)
    {
        var selected = Editor.Selected!;
        await CommitAsync(async () =>
        {
            await Editor.Catalog.SetEnabledAsync(selected, !selected.Enabled);
            Editor.Refresh(selected.Id);
        });
        Enabled.IsChecked = Editor.Selected!.Enabled;
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        var item = Editor.Selected!;
        var action = AppLangResources.Get(Delete);
        if (await Dialog.ConfirmAsync(this, action, AppLangResources.Format(SkillDeletePrompt, item.Name), action, AppLangResources.Get(Cancel), isDanger: true))
        {
            await CommitAsync(async () =>
            {
                await Editor.Catalog.RemoveAsync(item);
                Editor.Refresh();
            });
        }
    }

    private async Task ImportAsync(SkillDescriptor? previous)
    {
        var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = AppLangResources.Get(SkillPickFolder),
            AllowMultiple = false,
        });
        if (selected.Count == 0)
        {
            return;
        }
        using var folder = selected[0];
        if (folder.TryGetLocalPath() is not { } path)
        {
            Editor.Error = AppLangResources.Get(SkillInvalidFile);
            return;
        }

        try
        {
            var package = await Editor.Catalog.InspectAsync(path, previous);
            var action = AppLangResources.Get(previous is null ? SkillImport : SkillUpdate);
            var preview = SkillSettingsEditor.Describe(package.Skill, previous);
            if (await Dialog.ConfirmAsync(this, action, preview, action, AppLangResources.Get(Cancel)))
            {
                await CommitAsync(async () =>
                {
                    await Editor.Catalog.ImportAsync(package, previous);
                    Editor.Refresh(package.Skill.Id);
                });
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Editor.Error = ex.Message;
        }
    }

    private async Task CommitAsync(Func<Task> save)
    {
        Editor.Busy = true;
        try
        {
            await save();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Editor.Error = ex.Message;
        }
        finally
        {
            Editor.Busy = false;
        }
    }
}
