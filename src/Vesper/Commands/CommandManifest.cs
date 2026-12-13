using System.Text.Json;
using System.Text.Json.Serialization;
using TKCode.Arc.Icons.Lucide;
using Vesper.Localization;
using Vesper.Services;

namespace Vesper.Commands;

/// <summary>内置清单只从程序集中读取，处理器和参数签名由应用定义。</summary>
internal static class CommandManifest
{
    internal static IReadOnlyList<LucideIconKind> Icons { get; } =
    [
        LucideIconKind.Activity, LucideIconKind.Server, LucideIconKind.SquareTerminal, LucideIconKind.Network,
        LucideIconKind.HardDrive, LucideIconKind.Container, LucideIconKind.Eraser, LucideIconKind.Database,
        LucideIconKind.Globe, LucideIconKind.Monitor, LucideIconKind.Sparkles, LucideIconKind.FileText,
    ];

    internal static bool IsName(string name)
    {
        return name.IsNotEmpty() && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
    }

    internal static bool IsIcon(string name, out LucideIconKind kind)
    {
        return Enum.TryParse(name, out kind) && Icons.Contains(kind) && Enum.GetName(kind).EqualsOrdinal(name);
    }

    internal static AgentSlashCommand[] Load()
    {
        using var stream = typeof(CommandManifest).Assembly.GetManifestResourceStream("Vesper.Commands.builtin.json") ?? throw new InvalidDataException("Missing embedded command manifest.");
        return Load(stream);
    }

    internal static AgentSlashCommand[] Load(Stream stream)
    {
        var definitions = JsonSerializer.Deserialize(stream, CommandJsonContext.Default.BuiltinCommandArray) ?? throw new JsonException();
        var reserved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new AgentSlashCommand[definitions.Length];
        for (var index = 0; index < definitions.Length; index++)
        {
            var item = definitions[index] ?? throw new InvalidDataException("Missing built-in command.");
            if (!IsName(item.Id) || !IsName(item.Name) || !IsIcon(item.Icon, out var icon))
            {
                throw new InvalidDataException($"Invalid built-in command {item.Id}.");
            }
            if (!item.Id.EqualsIgnoreCase(item.Name))
            {
                reserved.Add(item.Id, item.Id);
            }
            reserved.Add(item.Name, item.Id);
            foreach (var alias in item.Aliases)
            {
                if (!IsName(alias))
                {
                    throw new InvalidDataException($"Invalid alias for {item.Id}.");
                }
                reserved.Add(alias, item.Id);
            }
            var category = item.Category switch
            {
                "Diagnostics" => AppLangResourceKind.SlashDiagnostics,
                "Services" => AppLangResourceKind.SlashServices,
                "Session" => AppLangResourceKind.SlashSession,
                _ => throw new InvalidDataException($"Unknown category {item.Category}."),
            };
            AppLangResourceKind? prompt = item.Handler switch
            {
                "TerminalDiagnosis" => AppLangResourceKind.DiagnoseTerminalPrompt,
                "HealthCheck" => AppLangResourceKind.HealthCheckPrompt,
                "ServiceDiagnosis" => AppLangResourceKind.SlashServicePrompt,
                "Ports" => AppLangResourceKind.SlashPortsPrompt,
                "Disk" => AppLangResourceKind.SlashDiskPrompt,
                "Docker" => AppLangResourceKind.SlashDockerPrompt,
                "ClearChat" or "Migration" => null,
                _ => throw new InvalidDataException($"Unknown built-in handler {item.Handler}."),
            };
            var signature = item.Handler switch
            {
                "TerminalDiagnosis" => item.Parameters is [{ Name: "notes", Type: "Notes", Required: false }],
                "ServiceDiagnosis" => item.Parameters is [{ Name: "unit", Type: "ServiceUnit", Required: true }],
                _ => item.Parameters.Length == 0,
            };
            var execution = item.Handler switch
            {
                "ClearChat" => AgentSlashExecution.ClearChat,
                "Migration" => AgentSlashExecution.Migration,
                _ => AgentSlashExecution.Model,
            };
            if (!signature || item.AllowNotes != prompt.HasValue || !item.Execution.EqualsOrdinal(execution.ToString()))
            {
                throw new InvalidDataException($"Unexpected signature for {item.Id}.");
            }
            result[index] = new AgentSlashCommand(item.Id, item.Name, icon, category, item.Aliases, Resource(item.Description), Resource(item.Keywords), item.Parameters.Length == 0 ? null : Resource(item.Parameters[0].Hint), prompt, execution);
        }
        foreach (var id in new[] { "diagnose", "health", "clear" })
        {
            if (!result.Any(command => command.Id.EqualsOrdinal(id)))
            {
                throw new InvalidDataException($"Missing shortcut command {id}.");
            }
        }
        return result;
    }

    private static AppLangResourceKind Resource(string name)
    {
        if (!Enum.TryParse<AppLangResourceKind>(name, out var key) || !Enum.GetName(key).EqualsOrdinal(name))
        {
            throw new InvalidDataException($"Unknown resource {name}.");
        }
        return key;
    }
}

internal sealed record CommandParameter(string Name, string Type, bool Required, string Hint);

internal sealed record BuiltinCommand(string Id, string Name, string[] Aliases, string Icon, string Category, string Description, string Keywords, string Execution, string Handler, CommandParameter[] Parameters, bool AllowNotes);

/// <summary>外部文件只接受此类型。模板正文作为用户消息发送，不能引用内置处理器。</summary>
internal sealed record CommandTemplate(Guid Id, string Name, string Description, string Icon, string Prompt, bool Enabled)
{
    public override string ToString() => Name;
}

internal sealed record CommandFile(CommandTemplate[] Commands);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(BuiltinCommand[]))]
[JsonSerializable(typeof(CommandTemplate))]
[JsonSerializable(typeof(CommandFile))]
internal sealed partial class CommandJsonContext : JsonSerializerContext { }
