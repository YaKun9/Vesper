using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Vesper.Localization;
using Vesper.Services;
using Vesper.ViewModels;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Views;

public partial class RemoteFilesWindow : ArcWindow
{
    private bool _allowClose;
    private bool _confirming;

    public RemoteFilesWindow()
    {
        InitializeComponent();
        DragDrop.AddDragOverHandler(DropTarget, OnDragOver);
        DragDrop.AddDragLeaveHandler(DropTarget, OnDragLeave);
        DragDrop.AddDropHandler(DropTarget, OnDrop);
    }

    private RemoteFilesViewModel ViewModel => (RemoteFilesViewModel)DataContext!;

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ViewModel.Session.PropertyChanged += OnSessionChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        await ViewModel.RefreshAsync();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!_allowClose && ViewModel.IsDirty && e.CloseReason != WindowCloseReason.OSShutdown)
        {
            e.Cancel = true;
            if (!_confirming)
            {
                _ = ConfirmCloseAsync();
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        ArcLanguage.Changed -= OnLanguageChanged;
        ViewModel.Session.PropertyChanged -= OnSessionChanged;
        ViewModel.Close();
        base.OnClosed(e);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => ViewModel.RefreshLanguage();

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SshSessionService.IsConnected) or nameof(SshSessionService.IsConnecting))
        {
            ViewModel.CheckConnection();
        }
    }

    private async Task<bool> ConfirmAsync(AppLangResourceKind title, string message, bool danger = false)
    {
        if (_confirming)
        {
            return false;
        }

        _confirming = true;
        try
        {
            var action = AppLangResources.Get(title);
            return await Dialog.ConfirmAsync(this, action, message, action, AppLangResources.Get(Cancel), danger);
        }
        finally
        {
            _confirming = false;
        }
    }

    private Task<bool> ConfirmDiscardAsync() => ConfirmAsync(FilesDiscard, AppLangResources.Format(FilesDiscardNotice, ViewModel.DocumentPath), danger: true);

    private async Task ConfirmCloseAsync()
    {
        if (await ConfirmDiscardAsync())
        {
            _allowClose = true;
            Close();
        }
    }

    private void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ViewModel.GoCommand.Execute(null);
        }
    }

    private async void OnFileKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await OpenSelectionAsync();
        }
    }

    private async void OnOpenRow(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: RemoteEntry entry } && ReferenceEquals(entry, ViewModel.Selected))
        {
            await OpenSelectionAsync();
        }
    }

    private async void OnOpen(object? sender, RoutedEventArgs e) => await OpenSelectionAsync();

    private async Task OpenSelectionAsync()
    {
        // 切换文件时清除编辑器原有的撤销栈，避免在新文件里撤销到上一份内容。
        Editor.IsUndoEnabled = false;
        try
        {
            await ViewModel.OpenAsync();
        }
        finally
        {
            Editor.IsUndoEnabled = true;
        }
        if (ViewModel.IsEditing)
        {
            Editor.CaretIndex = 0;
            Editor.Focus();
        }
    }

    private async void OnBack(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsDirty || await ConfirmDiscardAsync())
        {
            await ViewModel.ExitEditorAsync();
            FileList.Focus();
        }
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (await ConfirmAsync(Save, AppLangResources.Format(FilesSaveConfirmation, ViewModel.Endpoint, ViewModel.DocumentPath)))
        {
            await ViewModel.SaveAsync();
        }
    }

    private async void OnApplyPermissions(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } entry || !ViewModel.CanManage)
        {
            return;
        }
        var mode = ViewModel.Permissions;
        if (mode.Length != 3 || mode.Any(c => c is < '0' or > '7'))
        {
            ViewModel.SetError(FilesModeHint);
            return;
        }
        if (await ConfirmAsync(FilesApplyMode, AppLangResources.Format(FilesModeConfirmation, ViewModel.Endpoint, entry.Path, mode)))
        {
            await ViewModel.SetPermissionsAsync(entry, mode);
        }
    }

    private async Task<ConversationTarget?> ChooseRecipientAsync()
    {
        var targets = ViewModel.AnalysisTargets();
        if (targets is [var only])
        {
            return only;
        }
        _confirming = true;
        Recipients.ItemsSource = targets;
        try
        {
            return await RecipientDialog.ShowAsync(this) as ConversationTarget;
        }
        finally
        {
            Recipients.ItemsSource = null;
            _confirming = false;
        }
    }

    private async void OnAnalyze(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } entry || !ViewModel.CanRead)
        {
            return;
        }
        if (_confirming || await ChooseRecipientAsync() is not { } target)
        {
            return;
        }
        // 文件窗口和设置窗口可以并存，发送时必须使用确认框展示的服务。
        if (ViewModel.CaptureRecipient(target) is not { } recipient)
        {
            ViewModel.SetError(ChooseChatModel);
            return;
        }
        var service = recipient.Settings;
        if (!AiModelService.TryGetEndpoint(service.Endpoint, out var endpoint))
        {
            ViewModel.SetError(AiInvalidEndpoint);
            return;
        }
        if (service.ApiKey.IsBlank() || service.Model.IsBlank())
        {
            ViewModel.SetError(service.ApiKey.IsBlank() ? AiApiKeyRequired : AiEndpointAndModelRequired);
            return;
        }
        var notice = $"{recipient.Conversation.Title} · {service.ServiceName}\n" + AppLangResources.Format(FilesAnalysisNotice, ViewModel.Endpoint, entry.Path, endpoint.AbsoluteUri, service.Model);
        if (await ConfirmAsync(FilesAnalyze, notice) && await ViewModel.AnalyzeAsync(entry, recipient) && Owner is Window owner)
        {
            if (owner.FindDescendantOfType<MainView>() is { AgentPaneState.Shown: false } main)
            {
                main.ToggleAgentPane();
            }
            owner.Activate();
        }
    }

    private async void OnDownload(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } entry || !ViewModel.CanRead)
        {
            return;
        }
        try
        {
            // 远端文件名仅作建议。目标路径必须来自本地选择器，避免把远端路径解释为本机目录。
            using var target = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = AppLangResources.Get(FilesDownload),
                SuggestedFileName = entry.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? entry.Name : null,
                ShowOverwritePrompt = false,
            });
            if (target is null)
            {
                return;
            }
            if (target.TryGetLocalPath() is not { } destination)
            {
                ViewModel.SetError(FilesLocalRequired);
                return;
            }
            await ViewModel.DownloadAsync(entry, destination);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            ViewModel.SetError(FilesOperationFailed);
        }
    }

    private async void OnUpload(object? sender, RoutedEventArgs e)
    {
        try
        {
            var selection = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = AppLangResources.Get(FilesUpload), AllowMultiple = true });
            await UploadFilesAsync(selection);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            ViewModel.SetError(FilesOperationFailed);
        }
    }

    private bool CanDrop(DragEventArgs e) => !ViewModel.IsBusy && ViewModel.HasCurrentAddress && e.DataTransfer.Formats.Contains(DataFormat.File);

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = CanDrop(e);
        DropTarget.Classes.Set("drag-over", canDrop);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => DropTarget.Classes.Set("drag-over", false);

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        DropTarget.Classes.Set("drag-over", false);
        e.Handled = true;
        e.DragEffects = DragDropEffects.None;
        try
        {
            if (CanDrop(e) && e.DataTransfer.TryGetFiles() is { } files)
            {
                e.DragEffects = DragDropEffects.Copy;
                await UploadFilesAsync(files);
            }
        }
        catch (Exception)
        {
            ViewModel.SetError(FilesOperationFailed);
        }
    }

    private async Task UploadFilesAsync(IReadOnlyList<IStorageItem> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        // 拖放对象只在事件有效期间可用，先提取本机路径再异步传输。
        var paths = new List<string>(items.Count);
        try
        {
            foreach (var item in items)
            {
                if (item is not IStorageFile || item.TryGetLocalPath() is not { } path)
                {
                    ViewModel.SetError(FilesLocalRequired);
                    return;
                }
                paths.Add(path);
            }
        }
        finally
        {
            foreach (var item in items)
            {
                item.Dispose();
            }
        }
        await ViewModel.UploadAsync(paths);
    }
}
