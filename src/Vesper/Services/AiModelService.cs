using System.ClientModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;
using Microsoft.Extensions.AI;
using OpenAI;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

internal static class AiModelService
{
    // SDK 将密钥加入 HttpClient 默认请求头；仅共享连接池，各配置独占请求头。
    private static readonly SocketsHttpHandler _anthropicHandler = new() { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };

    public static IChatClient CreateClient(AiSettings settings)
    {
        var endpoint = GetEndpoint(settings);
        if (settings.Model.IsBlank())
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiEndpointAndModelRequired));
        }

        return settings.Protocol switch
        {
            AiProtocol.ChatCompletions => CreateOpenAi(settings, endpoint).GetChatClient(settings.Model).AsIChatClient(),
#pragma warning disable OPENAI001 // 锁定版本的 Responses 客户端仍标记为实验 API。
            AiProtocol.Responses => CreateOpenAi(settings, endpoint).GetResponsesClient().AsIChatClient(settings.Model),
#pragma warning restore OPENAI001
            AiProtocol.Messages => CreateMessagesClient(settings, endpoint),
            _ => throw new ArgumentOutOfRangeException(nameof(settings)),
        };
    }

    public static async Task<string[]> ListModelsAsync(AiSettings settings, CancellationToken ct)
    {
        var endpoint = GetEndpoint(settings);
        if (settings.Protocol == AiProtocol.Messages)
        {
            return await ListMessagesModelsAsync(settings, endpoint, ct);
        }

        var models = await CreateOpenAi(settings, endpoint).GetOpenAIModelClient().GetModelsAsync(ct);
        return [.. models.Value.Select(model => model.Id)];
    }

    public static async Task TestConnectionAsync(AiSettings settings, CancellationToken ct)
    {
        using var client = CreateClient(settings);
        var hasText = false;
        var finished = false;
        await foreach (var update in client.GetStreamingResponseAsync("Reply only OK.", cancellationToken: ct))
        {
            hasText |= !string.IsNullOrWhiteSpace(update.Text);
            finished |= update.FinishReason == ChatFinishReason.Stop;
        }
        if (!hasText || !finished)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiIncompleteResponse));
        }
    }

    internal static bool TryGetEndpoint(string address, [NotNullWhen(true)] out Uri? endpoint)
    {
        return Uri.TryCreate(address, UriKind.Absolute, out endpoint) &&
            (endpoint.Scheme == Uri.UriSchemeHttps || endpoint.Scheme == Uri.UriSchemeHttp) &&
            endpoint.UserInfo.Length == 0 && endpoint.Fragment.Length == 0 && endpoint.Query.Length == 0;
    }

    private static async Task<string[]> ListMessagesModelsAsync(AiSettings settings, Uri endpoint, CancellationToken ct)
    {
        using var client = CreateAnthropic(settings, endpoint);
        // 兼容目录仅要求模型标识与分页信息，网关不一定返回官方模型的 lifecycle。
        var ids = new List<string>();
        var directory = endpoint.AbsoluteUri.TrimEnd('/') + "/v1/models";
        string? cursor = null;
        while (true)
        {
            var path = cursor is null ? directory : directory + "?after_id=" + Uri.EscapeDataString(cursor);
            var page = await client.HttpClient.GetFromJsonAsync(path, ModelDirectoryJsonContext.Default.ModelDirectoryPage, ct) ?? throw new JsonException();
            ids.AddRange(page.Data.Select(model => model.Id));
            if (!page.HasMore)
            {
                break;
            }
            if (string.IsNullOrEmpty(page.LastId) || page.LastId == cursor)
            {
                throw new JsonException("Invalid model pagination cursor.");
            }
            cursor = page.LastId;
        }
        return [.. ids];
    }

    private static Uri GetEndpoint(AiSettings settings)
    {
        if (settings.ApiKey.IsBlank())
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiApiKeyRequired));
        }
        if (!TryGetEndpoint(settings.Endpoint, out var endpoint))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiInvalidEndpoint));
        }
        return endpoint;
    }

    private static OpenAIClient CreateOpenAi(AiSettings settings, Uri endpoint) => new(new ApiKeyCredential(settings.ApiKey), new OpenAIClientOptions { Endpoint = endpoint });

    private static IChatClient CreateMessagesClient(AiSettings settings, Uri endpoint)
    {
        return CreateAnthropic(settings, endpoint).AsBuilder().ConfigureOptions(options =>
        {
            options.ModelId = settings.Model;
            // Messages 要求 max_tokens；SDK 默认的 250 个输出 token 会截断普通排障答复。
            options.MaxOutputTokens ??= 4096;
        }).Build();
    }

    private static AnthropicClient CreateAnthropic(AiSettings settings, Uri endpoint)
    {
        var http = new HttpClient(_anthropicHandler, disposeHandler: false);
        return new AnthropicClient(httpClient: http, baseUri: endpoint, authorizations: [new EndPointAuthorization { Type = "ApiKey", Location = "Header", Name = "x-api-key", Value = settings.ApiKey }]);
    }
}

internal sealed record ModelDirectoryEntry(string Id);
internal sealed record ModelDirectoryPage(ModelDirectoryEntry[] Data, bool HasMore, string? LastId = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ModelDirectoryPage))]
internal sealed partial class ModelDirectoryJsonContext : JsonSerializerContext { }
