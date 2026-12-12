using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.ViewModels;

/// <summary>一次服务编辑持有自己的密钥、候选目录和逐模型草稿。保存前不影响正在使用的服务。</summary>
public sealed partial class AiSettingsEditor : ObservableObject
{
    private readonly AiServiceProfile? _original;
    private AppLangResourceKind? _statusKind;

    internal AiSettingsEditor(AiServiceProfile? service)
    {
        _original = service;
        ServiceId = service?.ServiceId ?? Guid.NewGuid();
        Name = service?.Name ?? string.Empty;
        Enabled = service?.Enabled ?? true;
        Protocol = service?.Protocol ?? AiProtocol.ChatCompletions;
        Endpoint = service?.Endpoint ?? string.Empty;
        ApiKey = service?.ApiKey ?? string.Empty;
        if (service is not null)
        {
            Models = service.Directory;
            foreach (var model in service.Models)
            {
                Items.Add(new AiModelDraft(model));
            }
            Selected = Items.FirstOrDefault();
        }
    }

    public bool IsExisting => _original is not null;

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointHint), nameof(EndpointDescription))]
    public partial AiProtocol Protocol { get; set; }

    [ObservableProperty]
    public partial string Endpoint { get; set; }

    [ObservableProperty]
    public partial string Model { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ApiKey { get; set; }

    [ObservableProperty]
    public partial string[] Models { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMoveUp), nameof(CanMoveDown))]
    public partial AiModelDraft? Selected { get; set; }

    [ObservableProperty]
    public partial bool ShowCapabilities { get; set; }

    public ObservableCollection<AiModelDraft> Items { get; } = [];
    public bool CanMoveUp => Selected is not null && Items.IndexOf(Selected) > 0;
    public bool CanMoveDown => Selected is not null && Items.IndexOf(Selected) < Items.Count - 1;

    public string Status { get => _statusKind is { } kind ? AppLangResources.Get(kind) : field; private set; } = string.Empty;

    public string EndpointDescription => AppLangResources.Get(Protocol == AiProtocol.Messages ? AppLangResourceKind.AiClaudeEndpointDescription : AppLangResourceKind.AiEndpointDescription);

    public string EndpointHint => AppLangResources.Get(Protocol == AiProtocol.Messages ? AppLangResourceKind.AiClaudeEndpoint : AppLangResourceKind.AiEndpointExample);

    internal Guid ServiceId { get; }

    internal AiServiceProfile? Build()
    {
        if (Endpoint.HasValue() && !AiModelService.TryGetEndpoint(Endpoint.Trim(), out _))
        {
            SetStatus(AppLangResourceKind.AiInvalidEndpoint);
            return null;
        }
        if (Name.IsBlank())
        {
            SetStatus(AppLangResourceKind.CatalogMissingName);
            return null;
        }
        if (Model.HasValue())
        {
            AddModel();
        }
        var models = new List<AiModelProfile>(Items.Count);
        foreach (var item in Items)
        {
            if (item.Build() is not { } model)
            {
                Selected = item;
                ShowCapabilities = true;
                SetStatus(AppLangResourceKind.CatalogInvalidLimits);
                return null;
            }
            models.Add(model);
        }
        var address = Endpoint.Trim();
        var key = ApiKey.Trim();
        var revision = _original?.Revision ?? 1;
        if (_original is not null && !_original.HasSameConnection(Protocol, address, key))
        {
            revision = checked(revision + 1);
        }
        return new AiServiceProfile
        {
            ServiceId = ServiceId,
            Revision = revision,
            Name = Name.Trim(),
            Enabled = Enabled,
            Endpoint = address,
            ApiKey = key,
            Protocol = Protocol,
            Models = models,
            Directory = Models,
        };
    }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(EndpointHint));
        OnPropertyChanged(nameof(EndpointDescription));
        OnPropertyChanged(nameof(Status));
    }

    internal void SetStatus(AppLangResourceKind? kind, string? error = null)
    {
        _statusKind = kind;
        Status = error ?? string.Empty;
        OnPropertyChanged(nameof(Status));
    }

    internal void CancelRequests()
    {
        FetchModelsCommand.Cancel();
        TestConnectionCommand.Cancel();
        VerifyCommand.Cancel();
    }

    private static string FormatError(AiSettings settings, Exception error)
    {
        var message = SensitiveDataRedactor.RedactModelError(error, settings.ApiKey);
        if (error is Anthropic.ApiException { StatusCode: { } status })
        {
            message = $"HTTP {(int)status} · {message}";
        }
        var protocol = settings.Protocol == AiProtocol.ChatCompletions ? "Chat Completions" : settings.Protocol.ToString();
        return AppLangResources.Format(AppLangResourceKind.AiRequestFailed, protocol, message);
    }

    partial void OnProtocolChanged(AiProtocol value) => InvalidateDirectory();
    partial void OnEndpointChanged(string value) => InvalidateDirectory();
    partial void OnApiKeyChanged(string value) => InvalidateDirectory();

    partial void OnModelChanged(string value)
    {
        TestConnectionCommand.Cancel();
        SetStatus(null);
    }

    partial void OnSelectedChanged(AiModelDraft? oldValue, AiModelDraft? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnModelEdited;
        }
        newValue?.PropertyChanged += OnModelEdited;
        TestConnectionCommand.Cancel();
        VerifyCommand.Cancel();
        SetStatus(null);
    }

    private void OnModelEdited(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AiModelDraft.Images) or nameof(AiModelDraft.Tools) or nameof(AiModelDraft.Streaming)
            or nameof(AiModelDraft.SelectedEffort) or nameof(AiModelDraft.SelectedEffortEnabled))
        {
            VerifyCommand.Cancel();
            TestConnectionCommand.Cancel();
            SetStatus(null);
        }
    }

    private void InvalidateDirectory()
    {
        CancelRequests();
        Models = [];
        foreach (var item in Items)
        {
            item.ClearVerification();
        }
        SetStatus(null);
    }

    [RelayCommand]
    private void AddModel()
    {
        var model = Model.Trim();
        if (model.Length == 0)
        {
            return;
        }
        var item = Items.FirstOrDefault(i => i.ModelId == model);
        if (item is null)
        {
            item = new AiModelDraft(new AiModelProfile { ModelId = model });
            Items.Add(item);
        }
        Selected = item;
        Model = string.Empty;
        RefreshOrder();
    }

    [RelayCommand]
    private void RemoveModel()
    {
        var index = Items.IndexOf(Selected!);
        Items.RemoveAt(index);
        Selected = Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];
        RefreshOrder();
    }

    [RelayCommand]
    private void MoveUp() => Move(-1);

    [RelayCommand]
    private void MoveDown() => Move(1);

    private void Move(int delta)
    {
        var item = Selected!;
        var index = Items.IndexOf(item);
        Items.Move(index, index + delta);
        Selected = item;
        RefreshOrder();
    }

    private void RefreshOrder()
    {
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
    }

    [RelayCommand]
    private void ToggleCapabilities() => ShowCapabilities = !ShowCapabilities;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task FetchModelsAsync(CancellationToken ct)
    {
        var settings = GetSettings(Model);
        SetStatus(null);
        try
        {
            var models = await AiModelService.ListModelsAsync(settings, ct);
            ct.ThrowIfCancellationRequested();
            Models = [.. models.Where(id => id.HasValue()).Distinct(StringComparer.Ordinal)];
            if (Models.Length == 0)
            {
                SetStatus(AppLangResourceKind.AiNoModels);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var error = FormatError(settings, ex);
            if (Models.Length != 0)
            {
                error = AppLangResources.Format(AppLangResourceKind.CatalogNotRefreshed, error);
            }
            SetStatus(null, error);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 表单已变更或窗口已关闭，丢弃旧响应。
        }
    }

    private AiSettings GetSettings(string model) => new() { ServiceId = ServiceId, Protocol = Protocol, Endpoint = Endpoint.Trim(), Model = model.Trim(), ApiKey = ApiKey.Trim() };

    [RelayCommand]
    private Task TestConnectionAsync(CancellationToken ct) => CheckAsync(null, ct);

    [RelayCommand]
    private Task VerifyAsync(string capability, CancellationToken ct) => CheckAsync(capability, ct);

    private async Task CheckAsync(string? capability, CancellationToken ct)
    {
        var item = Selected;
        var model = capability is null && Model.HasValue() ? Model.Trim() : item?.ModelId ?? string.Empty;
        var settings = GetSettings(model);
        SetStatus(null);
        try
        {
            if (capability is null)
            {
                VerifyCommand.Cancel();
                await AiModelService.TestConnectionAsync(settings, ct);
            }
            else
            {
                TestConnectionCommand.Cancel();
                if (capability == nameof(AiModelDraft.SelectedEffort))
                {
                    settings.ReasoningEffort = item!.SelectedEffort;
                }
                await AiModelService.TestCapabilitiesAsync(settings, capability == nameof(AiModelDraft.Images), capability == nameof(AiModelDraft.Tools), ct);
            }
            ct.ThrowIfCancellationRequested();
            if (item?.ModelId == model)
            {
                // 写回验证结果会触发字段变更。只取消用户编辑前的请求，不取消刚完成的检查。
                item.PropertyChanged -= OnModelEdited;
                item.MarkVerified(capability ?? nameof(AiModelDraft.Streaming));
                item.PropertyChanged += OnModelEdited;
            }
            SetStatus(AppLangResourceKind.AiConnected);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            SetStatus(null, FormatError(settings, ex));
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 已取消的请求不能更新新表单。
        }
    }
}
