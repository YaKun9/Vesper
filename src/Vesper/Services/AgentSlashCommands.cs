using TKCode.Arc.Icons.Lucide;
using Vesper.Commands;
using Vesper.Localization;
using Vesper.Settings;
using Vesper.Utilities;

namespace Vesper.Services;

public enum AgentSlashExecution
{
    Model,
    ClearChat,
    Migration,
}

public sealed class AgentSlashCommand
{
    private readonly AppLangResourceKind _description;
    private readonly AppLangResourceKind _keywords;

    internal AgentSlashCommand(string id, string name, LucideIconKind icon, AppLangResourceKind category, string[] aliases, AppLangResourceKind description, AppLangResourceKind keywords, AppLangResourceKind? parameterHint, AppLangResourceKind? prompt, AgentSlashExecution execution)
    {
        Id = id;
        Text = $"/{name}";
        Icon = icon;
        Category = category;
        Aliases = aliases;
        _description = description;
        _keywords = keywords;
        ParameterHint = parameterHint;
        Prompt = prompt;
        Execution = execution;
    }

    internal AgentSlashCommand(CommandTemplate template, LucideIconKind icon)
    {
        Id = template.Id.ToString();
        Text = $"/{template.Name}";
        Icon = icon;
        Category = AppLangResourceKind.SlashCustom;
        Template = template;
        Aliases = [];
    }

    public string Id { get; }
    public string Text { get; }
    public LucideIconKind Icon { get; }
    public AppLangResourceKind? ParameterHint { get; }
    public AppLangResourceKind? Prompt { get; }
    public bool IsCustom => Template is not null;
    public bool RequiresArgument => Prompt == AppLangResourceKind.SlashServicePrompt;
    public bool RequiresConnection => Prompt is not (null or AppLangResourceKind.DiagnoseTerminalPrompt);
    public bool AllowNotes => Execution == AgentSlashExecution.Model;
    public AgentSlashExecution Execution { get; } = AgentSlashExecution.Model;

    internal CommandTemplate? Template { get; }
    internal AppLangResourceKind Category { get; }
    internal string[] Aliases { get; }
    internal string Description => Template?.Description ?? AppLangResources.Get(_description);
    internal string Keywords => IsCustom ? string.Empty : AppLangResources.Get(_keywords);
}

public sealed record AgentSlashSuggestion(AgentSlashCommand Command, string ParameterHint, string Description, string Group)
{
    public string UnavailableReason { get; init; } = string.Empty;
    public bool IsGroupStart { get; init; }
    internal string Keywords { get; } = Command.Keywords;
}

internal sealed record ParsedAgentSlashCommand(string Name, AgentSlashCommand? Command, string Target, string Notes, AppLangResourceKind? Error)
{
    internal string GetErrorText()
    {
        return Error switch
        {
            AppLangResourceKind.SlashRequiredArgument when Command?.ParameterHint is { } hint => AppLangResources.Format(Error.Value, Name, AppLangResources.Get(hint)),
            { } error => AppLangResources.Format(error, Name),
            null => string.Empty,
        };
    }

    internal string CreateModelPrompt()
    {
        var prompt = Command!.Template?.Prompt;
        if (prompt is null)
        {
            var resource = Command.Prompt!.Value;
            prompt = Target.Length > 0 ? AppLangResources.Format(resource, Target) : AppLangResources.Get(resource);
        }
        if (Notes.Length == 0)
        {
            return prompt;
        }

        var notes = AppLangResources.Format(AppLangResourceKind.SlashPromptNotes, Notes);
        return $"{prompt}\n\n{notes}";
    }
}

/// <summary>桌面实例共享同一份只读内置目录及当前用户保存的模板快照。</summary>
public static class AgentSlashCommands
{
    internal static event Action? Changed
    {
        add => Registry.Changed += value;
        remove => Registry.Changed -= value;
    }

    public static AgentSlashCommand Diagnose => Registry.Builtin("diagnose");
    public static AgentSlashCommand Health => Registry.Builtin("health");
    public static AgentSlashCommand Clear => Registry.Builtin("clear");
    internal static AgentSlashCommand Migrate => Registry.Builtin("migrate");

    internal static CommandRegistry Registry { get; } = new(AppPaths.CommandsFile, AppSettings.Current);
    internal static string CommandFileError => Registry.FileError;
    internal static void Initialize() => Registry.Reload();
    internal static void RecordUse(AgentSlashCommand command) => Registry.RecordUse(command);
    internal static AgentSlashSuggestion[] GetSuggestions(string? input) => Registry.GetSuggestions(input);
    internal static ParsedAgentSlashCommand? Parse(string input) => Registry.Parse(input);
}
