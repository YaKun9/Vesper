using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Models;

namespace Vesper.Services;

// 只接受目录明确声明的字段。模型名称、原生端点和推理开关都不能证明支持某个参数。
internal sealed record ModelDirectoryEntry(string Id)
{
    public string? DisplayName { get; init; }
    public string? MagpieLabel { get; init; }
    public int? ContextWindow { get; init; }
    public int? ContextLength { get; init; }
    public int? MaxInputTokens { get; init; }
    public int? MaxOutputTokens { get; init; }
    public JsonElement Modalities { get; init; }
    public bool? ToolCall { get; init; }
    public string[]? SupportedParameters { get; init; }
    public string[]? ReasoningLevels { get; init; }
    public ModelReasoningLevel[]? SupportedReasoningLevels { get; init; }

    internal AiModelProfile ToProfile(AiProtocol protocol)
    {
        bool? images = null;
        if (Modalities.ValueKind == JsonValueKind.Object && Modalities.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array)
        {
            images = input.EnumerateArray().Any(value => value.ValueEquals("image"));
        }
        var tools = ToolCall ?? Parameter("tools");
        var context = ContextWindow ?? ContextLength ?? MaxInputTokens;
        var levels = ReasoningLevels ?? SupportedReasoningLevels?.Select(item => item.Effort) ?? [];
        var efforts = levels.Where(value => AiReasoning.Supports(protocol, value)).Distinct(StringComparer.Ordinal).ToArray();
        var caps = new AiModelCapabilities
        {
            Images = images,
            DeclaredImages = images.HasValue,
            Tools = tools,
            DeclaredTools = tools.HasValue,
            ContextWindow = context,
            DeclaredContextWindow = context.HasValue,
            MaxOutputTokens = MaxOutputTokens,
            DeclaredMaxOutputTokens = MaxOutputTokens.HasValue,
            ReasoningEfforts = efforts,
            DeclaredReasoningEfforts = efforts,
        };
        if (Id.IsBlank() || !caps.IsValid(protocol))
        {
            throw new JsonException("Invalid model directory entry.");
        }
        return new AiModelProfile { ModelId = Id, CatalogName = DisplayName?.Trim() ?? string.Empty, Enabled = false, Capabilities = caps };
    }

    private bool? Parameter(string key) => SupportedParameters?.Contains(key, StringComparer.Ordinal) == true ? true : null;
}

internal sealed record ModelReasoningLevel(string Effort);
internal sealed record ModelDirectoryPage(ModelDirectoryEntry[] Data, bool HasMore = false, string? LastId = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ModelDirectoryPage))]
internal sealed partial class ModelDirectoryJsonContext : JsonSerializerContext { }
