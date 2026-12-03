using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.ViewModels;

public sealed partial class AiSettingsEditor : ObservableObject
{
    private AppLangResourceKind? _statusKind;

    internal AiSettingsEditor(AiSettings settings)
    {
        Protocol = settings.Protocol;
        Endpoint = settings.Endpoint;
        Model = settings.Model;
        ApiKey = settings.ApiKey;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointHint), nameof(EndpointDescription))]
    public partial AiProtocol Protocol { get; set; }

    [ObservableProperty]
    public partial string Endpoint { get; set; }

    [ObservableProperty]
    public partial string Model { get; set; }

    [ObservableProperty]
    public partial string ApiKey { get; set; }

    [ObservableProperty]
    public partial string[] Models { get; private set; } = [];

    public string Status { get => _statusKind is { } kind ? AppLangResources.Get(kind) : field; private set; } = string.Empty;

    public string EndpointDescription => AppLangResources.Get(Protocol == AiProtocol.Messages ? AppLangResourceKind.AiClaudeEndpointDescription : AppLangResourceKind.AiEndpointDescription);

    public string EndpointHint => AppLangResources.Get(Protocol == AiProtocol.Messages ? AppLangResourceKind.AiClaudeEndpoint : AppLangResourceKind.AiEndpointExample);

    internal AiSettings GetSettings() => new() { Protocol = Protocol, Endpoint = Endpoint.Trim(), Model = Model.Trim(), ApiKey = ApiKey.Trim() };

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
    }

    private static string FormatError(AiSettings settings, Exception error)
    {
        var message = error.Message;
        if (settings.ApiKey.Length != 0)
        {
            message = message.Replace(settings.ApiKey, "***", StringComparison.Ordinal);
        }
        if (error is Anthropic.ApiException { StatusCode: { } status })
        {
            message = $"HTTP {(int)status} · {message}";
        }
        var protocol = settings.Protocol == AiProtocol.ChatCompletions ? "Chat Completions" : settings.Protocol.ToString();
        return AppLangResources.Format(AppLangResourceKind.AiRequestFailed, protocol, SensitiveDataRedactor.Redact(message));
    }

    partial void OnProtocolChanged(AiProtocol value) => InvalidateDirectory();
    partial void OnEndpointChanged(string value) => InvalidateDirectory();
    partial void OnApiKeyChanged(string value) => InvalidateDirectory();

    partial void OnModelChanged(string value)
    {
        TestConnectionCommand.Cancel();
        SetStatus(null);
    }

    private void InvalidateDirectory()
    {
        CancelRequests();
        Models = [];
        SetStatus(null);
    }

    [RelayCommand]
    private async Task FetchModelsAsync(CancellationToken ct)
    {
        var settings = GetSettings();
        Models = [];
        SetStatus(null);
        try
        {
            var models = await AiModelService.ListModelsAsync(settings, ct);
            ct.ThrowIfCancellationRequested();
            Models = models;
            if (models.Length == 0)
            {
                SetStatus(AppLangResourceKind.AiNoModels);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            SetStatus(null, FormatError(settings, ex));
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 表单已变更或窗口已关闭，丢弃旧响应。
        }
    }

    [RelayCommand]
    private async Task TestConnectionAsync(CancellationToken ct)
    {
        var settings = GetSettings();
        SetStatus(null);
        try
        {
            await AiModelService.TestConnectionAsync(settings, ct);
            ct.ThrowIfCancellationRequested();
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
