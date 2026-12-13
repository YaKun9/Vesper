using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Models;

internal static class AiReasoning
{
    internal static bool Supports(AiProtocol protocol, string level)
    {
        return level is "low" or "medium" or "high" or "xhigh" or "max" || (protocol != AiProtocol.Messages && level is "ultra" or "persistent");
    }

    internal static string Label(string value)
    {
        return value switch
        {
            "low" => AppLangResources.Get(ChatReasoningLow),
            "medium" => AppLangResources.Get(ChatReasoningMedium),
            "high" => AppLangResources.Get(ChatReasoningHigh),
            "xhigh" => AppLangResources.Get(ChatReasoningXHigh),
            "max" => "Max",
            "ultra" => "Ultra",
            "persistent" => "Persistent",
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
    }
}
