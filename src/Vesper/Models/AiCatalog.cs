using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Services;

namespace Vesper.Models;

public sealed record AiModelRef(Guid ServiceId, string ModelId);

/// <summary>能力未声明时保持未知。显式验证只记录成功结果，失败不推断能力。</summary>
public sealed record AiModelCapabilities
{
    public bool? Images { get; init; }
    public bool? Tools { get; init; }
    public bool? Streaming { get; init; }
    public bool VerifiedImages { get; init; }
    public bool VerifiedTools { get; init; }
    public bool VerifiedStreaming { get; init; }
    public string[] ReasoningEfforts { get; init; } = [];
    public string[] VerifiedReasoningEfforts { get; init; } = [];
    public int? ContextWindow { get; init; }
    public int? MaxOutputTokens { get; init; }

    internal bool IsValid()
    {
        return ContextWindow is not (<= 0 or > 100_000_000) &&
            MaxOutputTokens is not (<= 0 or > 100_000_000) && !(MaxOutputTokens > ContextWindow) &&
            (!VerifiedImages || Images == true) && (!VerifiedTools || Tools == true) && (!VerifiedStreaming || Streaming == true) &&
            ReasoningEfforts.All(level => level is "low" or "medium" or "high" or "xhigh") &&
            ReasoningEfforts.Distinct(StringComparer.Ordinal).Count() == ReasoningEfforts.Length &&
            VerifiedReasoningEfforts.All(level => ReasoningEfforts.Contains(level, StringComparer.Ordinal));
    }
}

public sealed record AiModelProfile
{
    public required string ModelId { get; init; }
    public string Alias { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public bool Favorite { get; init; }
    public AiModelCapabilities Capabilities { get; init; } = new();

    [JsonIgnore]
    public string DisplayName => Alias.OrDefault(ModelId);
}

public sealed record AiServiceProfile
{
    public required Guid ServiceId { get; init; }
    public required long Revision { get; init; }
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    public required AiProtocol Protocol { get; init; }
    public required string Endpoint { get; init; }

    [JsonIgnore]
    public string ApiKey { get; internal set; } = string.Empty;

    public required List<AiModelProfile> Models { get; init; }

    [JsonIgnore]
    public bool Configured => ApiKey.HasValue() && AiModelService.TryGetEndpoint(Endpoint, out _);

    [JsonIgnore]
    internal string[] Directory { get; init; } = [];

    // record 的默认 ToString 会打印属性，禁止把服务密钥带入日志。
    public override string ToString() => Name;

    internal bool HasSameConnection(AiProtocol protocol, string endpoint, string apiKey)
    {
        return Protocol == protocol && ApiKey == apiKey && (Endpoint == endpoint ||
            (AiModelService.TryGetEndpoint(Endpoint, out var oldAddress) && AiModelService.TryGetEndpoint(endpoint, out var newAddress) &&
            oldAddress.AbsoluteUri.TrimEnd('/') == newAddress.AbsoluteUri.TrimEnd('/')));
    }
}

/// <summary>只发布已成功提交的目录。客户端和对话取单次快照，不持有可编辑表单。</summary>
public sealed record AiCatalog
{
    public List<AiServiceProfile> Services { get; init; } = [];
    public AiModelRef? DefaultModel { get; init; }
    public bool SaveHistory { get; init; }

    public AiSettings? Resolve(AiModelRef? model)
    {
        if (model is null || Services.Find(s => s.ServiceId == model.ServiceId && s.Enabled) is not { Configured: true } service ||
            service.Models.Find(m => m.ModelId == model.ModelId && m.Enabled) is not { } profile)
        {
            return null;
        }

        return new AiSettings
        {
            ServiceId = service.ServiceId,
            Revision = service.Revision,
            ServiceName = service.Name,
            Protocol = service.Protocol,
            Endpoint = service.Endpoint,
            ApiKey = service.ApiKey,
            Model = profile.ModelId,
            DisplayName = profile.DisplayName,
            Capabilities = profile.Capabilities,
        };
    }

    internal static AiCatalog FromSettings(AiSettings settings)
    {
        var endpoint = settings.Endpoint.Trim();
        var name = AiModelService.TryGetEndpoint(endpoint, out var uri) ? uri.Authority : settings.Protocol.ToString();
        var service = new AiServiceProfile
        {
            ServiceId = settings.ServiceId,
            Revision = settings.Revision,
            Name = name,
            Protocol = settings.Protocol,
            Endpoint = endpoint,
            ApiKey = settings.ApiKey,
            Models = settings.Model.HasValue() ? [new AiModelProfile { ModelId = settings.Model.Trim(), Capabilities = settings.Capabilities }] : [],
        };
        return new AiCatalog
        {
            Services = [service],
            DefaultModel = service.Models.Count == 0 ? null : new AiModelRef(service.ServiceId, service.Models[0].ModelId),
        };
    }

    internal void Validate()
    {
        var services = new HashSet<Guid>();
        foreach (var service in Services)
        {
            if (service.ServiceId == Guid.Empty || !services.Add(service.ServiceId) || service.Revision <= 0 ||
                service.Name.IsBlank() || !Enum.IsDefined(service.Protocol) || service.Endpoint is null)
            {
                throw new JsonException("Invalid AI service.");
            }

            var models = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in service.Models)
            {
                if (model.ModelId.IsBlank() || !models.Add(model.ModelId) || model.Alias is null || !model.Capabilities.IsValid())
                {
                    throw new JsonException("Invalid AI model.");
                }
            }
        }
        if (DefaultModel is { } selected && !Services.Any(s => s.ServiceId == selected.ServiceId && s.Enabled && s.Models.Exists(m => m.Enabled && m.ModelId == selected.ModelId)))
        {
            throw new JsonException("Invalid default model.");
        }
    }
}
