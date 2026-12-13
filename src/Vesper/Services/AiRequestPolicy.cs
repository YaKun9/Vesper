using System.Runtime.CompilerServices;
using System.Text;
using Anthropic;
using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

/// <summary>在 SDK 工具循环内检查每次实际发送的内容。模型参数跟随本轮请求，绝不写回共享客户端。</summary>
internal sealed class AiRequestPolicy(IChatClient innerClient, AiProtocol protocol, string model) : DelegatingChatClient(innerClient)
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (OpsAgentService.CurrentTurn is { } turn)
        {
            await turn.BeforeRequestAsync(cancellationToken).ConfigureAwait(false);
        }
        if (options?.AdditionalProperties?.TryGetValue(nameof(AiRequestPolicy), out var limits) == true)
        {
            // 同一个回合的多次工具续接共用原选项。仅在发给协议客户端的副本中移除本地预算。
            options = options.Clone();
            options.AdditionalProperties!.Remove(nameof(AiRequestPolicy));
            messages = FitContext(messages, options, (AiModelCapabilities)limits!);
        }

        if (protocol == AiProtocol.Messages && options?.AdditionalProperties?.TryGetValue(nameof(EffortLevel), out var effort) == true)
        {
            // tryAGI 3.8.4-dev.71 不读取 Reasoning，且请求工厂的 MaxTokens 优先级更高。
            // 工具返回后可用空间可能已减少，必须在每次预算计算之后创建工厂。
            options = options.Clone();
            options.AdditionalProperties!.Remove(nameof(EffortLevel));
            var maxTokens = options.MaxOutputTokens ?? 4096;
            options.RawRepresentationFactory = _ =>
            {
                return new CreateMessageParams
                {
                    Model = model,
                    Messages = [],
                    MaxTokens = maxTokens,
                    OutputConfig = new OutputConfig { Effort = (EffortLevel)effort! },
                };
            };
        }

        var hasText = false;
        var hasCall = false;
        ChatFinishReason? finish = null;
        await foreach (var update in InnerClient.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            finish = update.FinishReason ?? finish;
            foreach (var content in update.Contents)
            {
                hasText |= content is TextContent text && text.Text.HasValue();
                hasCall |= content is FunctionCallContent;
            }
            yield return update;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if ((!hasText && !hasCall) || (finish != ChatFinishReason.Stop && !(hasCall && finish == ChatFinishReason.ToolCalls)))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiIncompleteResponse));
        }
    }

    internal static ChatOptions Options(AiSettings settings)
    {
        var capabilities = settings.Capabilities;
        var options = new ChatOptions { MaxOutputTokens = capabilities.MaxOutputTokens };
        if (capabilities.ContextWindow.HasValue || capabilities.Images == false)
        {
            options.AdditionalProperties = new() { [nameof(AiRequestPolicy)] = capabilities };
        }
        if (settings.Protocol == AiProtocol.Responses && capabilities.ContextWindow.HasValue)
        {
            // previous_response_id 指向服务端的整段历史，客户端无法从中排除旧回合。
            // 指定窗口时让 SDK 保留原生消息与调用配对，在本地按回合裁减。
#pragma warning disable OPENAI001 // 与 AiModelService 一致，锁定的 Responses SDK 仍标记为实验 API。
            options.RawRepresentationFactory = static _ => new OpenAI.Responses.CreateResponseOptions { StoredOutputEnabled = false };
#pragma warning restore OPENAI001
        }
        if (settings.ReasoningEffort is not { } level)
        {
            return options;
        }
        if (!capabilities.ReasoningEfforts.Contains(level, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiEffortUnavailable));
        }

        if (settings.Protocol == AiProtocol.Messages)
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[nameof(EffortLevel)] = level switch
            {
                "low" => EffortLevel.Low,
                "medium" => EffortLevel.Medium,
                "high" => EffortLevel.High,
                "xhigh" => EffortLevel.Xhigh,
                "max" => EffortLevel.Max,
                _ => throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiEffortUnavailable)),
            };
        }
        else if (level is "max" or "ultra" or "persistent")
        {
            // MEAI 的 ReasoningEffort 枚举止于 xhigh。经 SDK 原生可扩展类型逐字发送网关声明的档位。
            if (settings.Protocol == AiProtocol.ChatCompletions)
            {
#pragma warning disable OPENAI001 // 锁定的 SDK 将原生推理强度属性标为实验 API。
                options.RawRepresentationFactory = _ => new OpenAI.Chat.ChatCompletionOptions { ReasoningEffortLevel = level };
#pragma warning restore OPENAI001
            }
            else
            {
#pragma warning disable OPENAI001 // 同上，保留当前上下文预算对服务端历史的限制。
                options.RawRepresentationFactory = _ =>
                {
                    return new OpenAI.Responses.CreateResponseOptions
                    {
                        StoredOutputEnabled = capabilities.ContextWindow.HasValue ? false : null,
                        ReasoningOptions = new OpenAI.Responses.ResponseReasoningOptions { ReasoningEffortLevel = level },
                    };
                };
#pragma warning restore OPENAI001
            }
        }
        else
        {
            options.Reasoning = new ReasoningOptions
            {
                Effort = level switch
                {
                    "low" => ReasoningEffort.Low,
                    "medium" => ReasoningEffort.Medium,
                    "high" => ReasoningEffort.High,
                    "xhigh" => ReasoningEffort.ExtraHigh,
                    _ => throw new ArgumentOutOfRangeException(nameof(settings)),
                },
            };
        }
        return options;
    }

    private static IEnumerable<ChatMessage> FitContext(IEnumerable<ChatMessage> messages, ChatOptions options, AiModelCapabilities capabilities)
    {
        var history = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        if (capabilities.Images == false && history.Any(item => item.Contents.Any(content => content is DataContent)))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiImagesUnavailable));
        }
        if (capabilities.ContextWindow is not { } window)
        {
            return history;
        }

        // 目录不提供分词器。用 UTF-8 长度估算文字开销，同时预留系统指令、工具定义和回复的空间。
        var reserve = Math.Min(options.MaxOutputTokens ?? 4096, Math.Max(1, window / 4));
        var budget = (long)window - reserve - Estimate(options.Instructions);
        foreach (var tool in options.Tools ?? [])
        {
            budget -= Estimate(tool.Name) + Estimate(tool.Description);
            if (tool is AIFunctionDeclaration function)
            {
                budget -= Estimate(function.JsonSchema.GetRawText());
            }
        }

        // 从末尾按完整用户回合回溯，不拆命令、图片、同组审批及对应结果。系统消息始终保留。
        var first = 0;
        while (first < history.Count && history[first].Role == ChatRole.System)
        {
            budget -= Estimate(history[first++]);
        }
        var start = history.Count;
        long turn = 0;
        for (var i = history.Count - 1; i >= first; i--)
        {
            var item = history[i];
            turn += Estimate(item);
            if (i != first && (item.Role != ChatRole.User || !item.Contents.Any(content => content is TextContent or DataContent)))
            {
                continue;
            }
            if (turn > budget)
            {
                break;
            }
            budget -= turn;
            start = i;
            turn = 0;
        }
        if (start == history.Count)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiContextExceeded));
        }
        options.MaxOutputTokens = (int)Math.Min(options.MaxOutputTokens ?? 4096, budget + reserve);
        return start == first ? history : history.Take(first).Concat(history.Skip(start));
    }

    private static long Estimate(ChatMessage message)
    {
        long total = 8;
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text:
                    total += Estimate(text.Text);
                    break;
                case DataContent:
                    // 内联图片由服务端按像素编码，不能按 Base64 文本长度计费。
                    total += 2048;
                    break;
                case FunctionCallContent call:
                    total += Estimate(call.Name);
                    if (call.Arguments is not null)
                    {
                        foreach (var (name, value) in call.Arguments)
                        {
                            total += Estimate(name) + Estimate(value?.ToString());
                        }
                    }
                    break;
                case FunctionResultContent result:
                    total += Estimate(result.Result?.ToString());
                    break;
            }
        }
        return total;
    }

    private static int Estimate(string? value) => value is null ? 0 : (Encoding.UTF8.GetByteCount(value) + 1) / 2;
}
