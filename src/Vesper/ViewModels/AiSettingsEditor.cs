using System.Collections.ObjectModel;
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
        Directory = new AiModelDirectory(this);
    }

    public bool IsExisting => _original is not null;
    public AiModelDirectory Directory { get; }
    public bool HasEdits => Directory.Changed || Directory.Default != Settings.AppSettings.Current.Ai.DefaultModel || Model.HasValue();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceState))]
    public partial bool Connected { get; private set; }

    public bool IsReady => Enabled && ApiKey.HasValue() && AiModelService.TryGetEndpoint(Endpoint.Trim(), out _);

    public string ServiceState
    {
        get
        {
            if (!Enabled)
            {
                return AppLangResources.Get(AppLangResourceKind.CatalogDisabled);
            }
            if (!IsReady)
            {
                return AppLangResources.Get(AppLangResourceKind.CatalogIncomplete);
            }
            return AppLangResources.Get(Connected ? AppLangResourceKind.Connected : AppLangResourceKind.ModelListEnabled);
        }
    }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServiceState), nameof(IsReady))]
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
    public partial AiModelProfile[] Models { get; private set; } = [];

    [ObservableProperty]
    public partial AiModelDraft? Selected { get; set; }

    public ObservableCollection<AiModelDraft> Items { get; } = [];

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
        Directory.RefreshLanguage();
        OnPropertyChanged(nameof(ServiceState));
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

    partial void OnSelectedChanged(AiModelDraft? value)
    {
        TestConnectionCommand.Cancel();
        SetStatus(null);
    }

    private void InvalidateDirectory()
    {
        CancelRequests();
        Connected = false;
        OnPropertyChanged(nameof(ServiceState));
        OnPropertyChanged(nameof(IsReady));
        Models = [];
        foreach (var item in Items)
        {
            item.ApplyDirectory(null);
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
            var candidate = Models.FirstOrDefault(option => option.ModelId == model);
            item = new AiModelDraft(candidate is null ? new AiModelProfile { ModelId = model } : candidate with { Enabled = true });
            Items.Add(item);
        }
        Selected = item;
        Model = string.Empty;
    }

    [RelayCommand]
    private void RemoveModel()
    {
        var index = Items.IndexOf(Selected!);
        Items.RemoveAt(index);
        Selected = Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];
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
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task FetchModelsAsync(CancellationToken ct)
    {
        var settings = GetSettings(Model);
        SetStatus(null);
        try
        {
            var models = await AiModelService.ListModelsAsync(settings, ct);
            ct.ThrowIfCancellationRequested();
            Connected = true;
            var directory = models.ToDictionary(item => item.ModelId, StringComparer.Ordinal);
            foreach (var item in Items)
            {
                if (directory.TryGetValue(item.ModelId, out var profile))
                {
                    item.ApplyDirectory(profile);
                }
            }
            Models = models;
            if (Models.Length == 0)
            {
                SetStatus(AppLangResourceKind.AiNoModels);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Connected = false;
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
    private async Task TestConnectionAsync(CancellationToken ct)
    {
        var settings = GetSettings(Model.HasValue() ? Model : Selected?.ModelId ?? string.Empty);
        SetStatus(null);
        try
        {
            await AiModelService.TestConnectionAsync(settings, ct);
            ct.ThrowIfCancellationRequested();
            Connected = true;
            SetStatus(AppLangResourceKind.AiConnected);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Connected = false;
            SetStatus(null, FormatError(settings, ex));
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 已取消的请求不能更新新表单。
        }
    }
}
