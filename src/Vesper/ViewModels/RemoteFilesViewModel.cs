using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Services;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

/// <summary>
/// 文件窗口只使用打开时的 SFTP 工作区。切换标签页或同一标签重新连接都不能替换它。
/// </summary>
internal sealed partial class RemoteFilesViewModel : ObservableObject
{
    private readonly SftpWorkspace _workspace;
    private readonly MainViewModel _main;
    private CancellationTokenSource? _operation;
    private RemoteText? _document;
    private string _directory;
    private string? _writeResult;
    private bool _savedDuringEdit;
    private bool _closed;

    internal RemoteFilesViewModel(SshSessionService session, SftpWorkspace workspace, MainViewModel main)
    {
        Session = session;
        Endpoint = session.EndpointSummary;
        _workspace = workspace;
        _main = main;
        _directory = workspace.Home;
        Address = _directory;
    }

    public string Endpoint { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentAddress))]
    public partial string Address { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(CountLabel))]
    public partial IReadOnlyList<RemoteEntry> Entries { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManage))]
    [NotifyPropertyChangedFor(nameof(CanRead))]
    [NotifyPropertyChangedFor(nameof(CanOpen))]
    public partial RemoteEntry? Selected { get; set; }

    [ObservableProperty]
    public partial string Permissions { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool HasError { get; private set; }

    [ObservableProperty]
    public partial string Status { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentAddress))]
    public partial bool IsExpired { get; private set; }

    public bool HasCurrentAddress => !IsExpired && _directory == Address;
    public bool IsEditing => _document is not null;
    public string DocumentPath => _document?.Path ?? string.Empty;
    public bool IsDirty => _document is not null && _document.Text != Text;
    public bool IsEmpty => !IsBusy && !HasError && Entries.Count == 0;
    public bool CanRead => Selected is { IsFile: true, IsLink: false };
    public bool CanManage => CanOpen && Selected?.Permissions.Length == 3;
    public bool CanOpen => Selected is { IsDirectory: true, IsLink: false } || (CanRead && Selected?.Permissions.Length == 3);
    public string CountLabel => AppLangResources.Format(FilesCount, Entries.Count);

    internal SshSessionService Session { get; }

    internal bool IsBoundTo(SftpWorkspace workspace) => ReferenceEquals(workspace, _workspace);

    internal void RefreshLanguage() => OnPropertyChanged(nameof(CountLabel));

    internal void Close()
    {
        _closed = true;
        Cancel();
    }

    internal void CheckConnection()
    {
        if (!_workspace.IsCurrent)
        {
            IsExpired = true;
            Cancel();
            SetError(FilesExpired);
            if (_writeResult is not null)
            {
                Status = $"{_writeResult} · {Status}";
            }
        }
    }

    internal async Task OpenAsync()
    {
        if (Selected is not { } entry || !CanOpen)
        {
            return;
        }
        if (entry.IsDirectory)
        {
            await NavigateAsync(entry.Path);
            return;
        }

        await RunAsync(async ct =>
        {
            var document = await _workspace.OpenTextAsync(entry.Path, ct);
            ct.ThrowIfCancellationRequested();
            SetDocument(document);
            Status = string.Empty;
        });
    }

    internal Task SaveAsync()
    {
        if (_document is not { } document || !IsDirty)
        {
            return Task.CompletedTask;
        }
        return RunAsync(async ct =>
        {
            SetDocument(await _workspace.SaveTextAsync(document, Text, ct));
            _savedDuringEdit = true;
            _writeResult = AppLangResources.Get(FilesSaved);
            Status = _writeResult;
        });
    }

    internal async Task ExitEditorAsync()
    {
        if (IsBusy)
        {
            return;
        }
        SetDocument(null);
        // 保存后再次编辑并放弃仍需刷新。只读和从未提交的修改不改变目录快照。
        if (_savedDuringEdit)
        {
            _savedDuringEdit = false;
            await RunAsync(ct => RefreshAfterWriteAsync(AppLangResources.Get(FilesSaved), null, ct));
        }
    }

    internal Task SetPermissionsAsync(RemoteEntry entry, string mode)
    {
        return RunAsync(async ct =>
        {
            await _workspace.SetPermissionsAsync(entry, mode, ct);
            await RefreshAfterWriteAsync(AppLangResources.Get(FilesModeChanged), null, ct);
        });
    }

    internal ConversationTarget[] AnalysisTargets()
    {
        var conversations = _main.Conversations;
        var targets = conversations.Items.Where(item => !item.Archived)
            .SelectMany(item => item.Targets.Selected)
            .Where(target => target.Terminal == Session)
            .OrderByDescending(target => target.Owner.IsCurrent)
            .ThenByDescending(target => target.Owner.Records.Updated)
            .ToArray();
        // 仅首次从该终端发起对话时借用侧栏的空白会话。不能为已绑定的多主机会话另建接收方。
        return targets.Length == 0 ? conversations.For(Session).Targets.Selected : targets;
    }

    internal LogRecipient? CaptureRecipient(ConversationTarget target)
    {
        var item = target.Owner;
        if (item.Settings is not { } settings)
        {
            return null;
        }
        return new LogRecipient(target, item.Revision, target.Generation, Session.AgentConnectionId, settings, _main.Conversations.Current);
    }

    internal async Task<bool> AnalyzeAsync(RemoteEntry entry, LogRecipient recipient)
    {
        if (!recipient.Matches(Session))
        {
            SetError(LogAnalysisSettingsChanged);
            return false;
        }

        var sent = false;
        await RunAsync(async ct =>
        {
            try
            {
                await _main.AnalyzeRemoteLogAsync(Session, _workspace, entry.Path, recipient, ct);
                // 用户在文件窗口选择了另一份对话时显示结果，读取期间切到其他终端则保留焦点。
                if (_main.Conversations.Current == recipient.Selection && (_main.Workspace.Active || _main.SessionManager.ActiveSession == Session))
                {
                    _main.Conversations.Select(recipient.Conversation);
                }
                sent = true;
                Status = AppLangResources.Get(FilesAnalysisSent);
            }
            catch (InvalidOperationException ex)
            {
                // 仅显示助手给出的本地化前置条件错误，不输出远程文件内容或底层异常。
                HasError = true;
                Status = ex.Message;
            }
        });
        return sent;
    }

    internal Task UploadAsync(IReadOnlyList<string> paths)
    {
        return RunAsync(async ct =>
        {
            var uploaded = 0;
            try
            {
                foreach (var path in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(path);
                    Status = AppLangResources.Format(FilesUploading, name);
                    await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                    await _workspace.UploadAsync(source, SftpWorkspace.Join(_directory, name), ct);
                    uploaded++;
                }
            }
            catch (Exception ex) when (uploaded > 0)
            {
                HasError = true;
                var reason = ex is OperationCanceledException ? FilesUploadStopped : FailureMessage(ex);
                await RefreshAfterWriteAsync(AppLangResources.Format(FilesUploadPartial, uploaded, paths.Count), reason, ct);
                return;
            }
            await RefreshAfterWriteAsync(AppLangResources.Format(FilesUploaded, uploaded), null, ct);
        });
    }

    internal Task DownloadAsync(RemoteEntry entry, string destination)
    {
        return RunAsync(async ct =>
        {
            Status = AppLangResources.Format(FilesDownloading, entry.Name);
            await DownloadToFileAsync(entry, destination, ct);
            Status = AppLangResources.Get(FilesDownloaded);
        });
    }

    internal void SetError(AppLangResourceKind kind)
    {
        HasError = true;
        Status = AppLangResources.Get(kind);
    }

    [RelayCommand]
    internal Task RefreshAsync() => NavigateAsync(_directory);

    private static AppLangResourceKind FailureMessage(Exception error)
    {
        if (error is not RemoteFileException ex)
        {
            return FilesOperationFailed;
        }
        return ex.Failure switch
        {
            RemoteFileFailure.Disconnected => FilesExpired,
            RemoteFileFailure.AlreadyExists => FilesNoOverwrite,
            RemoteFileFailure.NotText => FilesNotText,
            RemoteFileFailure.TooLarge => FilesTooLarge,
            RemoteFileFailure.Changed => FilesChanged,
            RemoteFileFailure.InvalidPermissions => FilesModeHint,
            RemoteFileFailure.UnsupportedType => FilesUnsupported,
            RemoteFileFailure.InvalidPath => FilesInvalidPath,
            _ => FilesOperationFailed,
        };
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_operation is { } operation)
        {
            // 等待服务器确认创建或关闭时立即反馈，已提交的写入结果仍保留。
            if (_writeResult is null)
            {
                Status = AppLangResources.Get(FilesCanceling);
            }
            operation.Cancel();
        }
    }

    [RelayCommand]
    private Task GoAsync() => NavigateAsync(Address);

    [RelayCommand]
    private Task HomeAsync() => NavigateAsync(_workspace.Home);

    [RelayCommand]
    private Task ParentAsync() => NavigateAsync(SftpWorkspace.Parent(_directory));

    private Task NavigateAsync(string path)
    {
        return RunAsync(async ct =>
        {
            Status = AppLangResources.Get(FilesLoading);
            await LoadAsync(path, ct);
            Status = string.Empty;
        });
    }

    private async Task LoadAsync(string path, CancellationToken ct)
    {
        var entries = await _workspace.ListAsync(path, ct);
        ct.ThrowIfCancellationRequested();
        var previous = Selected?.Path;
        _directory = path;
        Address = path;
        OnPropertyChanged(nameof(HasCurrentAddress));
        Entries = entries;
        Selected = entries.FirstOrDefault(item => item.Path == previous);
    }

    private async Task RefreshAfterWriteAsync(string result, AppLangResourceKind? reason, CancellationToken ct)
    {
        // 已提交的结果独立于目录刷新。后续取消、刷新失败或换代都不能把已落盘的文件报告成未写入。
        _writeResult = result;
        Status = reason is { } kind ? $"{result} · {AppLangResources.Get(kind)}" : result;
        if (_closed || !_workspace.IsCurrent)
        {
            return;
        }
        try
        {
            await LoadAsync(_directory, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or RemoteFileException)
        {
            HasError = true;
            Status = $"{Status} · {AppLangResources.Get(FilesRefreshIncomplete)}";
        }
    }

    private void SetDocument(RemoteText? document)
    {
        _document = document;
        Text = document?.Text ?? string.Empty;
        OnPropertyChanged(nameof(DocumentPath));
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(IsDirty));
    }

    private async Task DownloadToFileAsync(RemoteEntry entry, string destination, CancellationToken ct)
    {
        // 仅提交完整文件。临时文件与目标同目录，取消、断线、目标已存在时均不触及原文件。
        if (File.Exists(destination))
        {
            throw new RemoteFileException(RemoteFileFailure.AlreadyExists);
        }
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".vesper-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Delete, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        var output = new FileStream(temporary, options);
        var removed = false;
        try
        {
            using (ct.Register(RemoveOnCancel))
            await using (output.ConfigureAwait(false))
            {
                await _workspace.DownloadAsync(entry.Path, output, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        catch
        {
            if (!removed)
            {
                File.Delete(temporary);
            }
            throw;
        }

        // 关窗后 UI 可能不再运行，远端 CLOSE 也可能仍在等待。仅在创建成功后登记，
        // 在提交前退订，避免取消后再次按旧路径删除其他文件。
        void RemoveOnCancel()
        {
            try
            {
                File.Delete(temporary);
                removed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 文件系统不允许删除打开的文件时，关闭本地流后再由上面的失败路径清理。
            }
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (IsBusy || _closed)
        {
            return;
        }
        CheckConnection();
        if (IsExpired)
        {
            return;
        }
        IsBusy = true;
        HasError = false;
        _writeResult = null;
        Status = AppLangResources.Get(FilesWorking);
        using var operation = _operation = new CancellationTokenSource();
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException)
        {
            Status = AppLangResources.Get(FilesCanceled);
        }
        catch (Exception ex)
        {
            SetError(FailureMessage(ex));
        }
        finally
        {
            _operation = null;
            IsBusy = false;
            CheckConnection();
        }
    }

    partial void OnSelectedChanged(RemoteEntry? value) => Permissions = value?.Permissions ?? string.Empty;

    partial void OnTextChanged(string value)
    {
        if (_writeResult is not null && IsDirty)
        {
            _writeResult = null;
            Status = string.Empty;
        }
    }
}
