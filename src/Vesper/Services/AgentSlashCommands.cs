using Vesper.Localization;

namespace Vesper.Services;

public enum AgentSlashExecution
{
    Model,
    ClearChat,
}

public sealed record AgentSlashCommand(string Text, bool RequiresArgument, AppLangResourceKind? ParameterHint, AppLangResourceKind Description, AgentSlashExecution Execution, AppLangResourceKind? Prompt);

public sealed record AgentSlashSuggestion(AgentSlashCommand Command, string ParameterHint, string Description);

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

    internal string CreateModelPrompt(AppLangResourceKind promptKind)
    {
        var prompt = Target.Length > 0 ? AppLangResources.Format(promptKind, Target) : AppLangResources.Get(promptKind);
        if (Notes.Length == 0)
        {
            return prompt;
        }

        var notes = AppLangResources.Format(AppLangResourceKind.SlashPromptNotes, Notes);
        return $"{prompt}\n\n{notes}";
    }
}

public static class AgentSlashCommands
{
    public static AgentSlashCommand Diagnose { get; } = new("/diagnose", false, AppLangResourceKind.SlashDiagnoseDetails, AppLangResourceKind.SlashDiagnoseDescription, AgentSlashExecution.Model, AppLangResourceKind.DiagnoseTerminalPrompt);
    public static AgentSlashCommand Health { get; } = new("/health", false, null, AppLangResourceKind.SlashHealthDescription, AgentSlashExecution.Model, AppLangResourceKind.HealthCheckPrompt);
    public static AgentSlashCommand Clear { get; } = new("/clear", false, null, AppLangResourceKind.SlashClearDescription, AgentSlashExecution.ClearChat, null);

    private static AgentSlashCommand[] Commands { get; } =
    [
        Diagnose,
        Health,
        new("/service", true, AppLangResourceKind.SlashServiceUnit, AppLangResourceKind.SlashServiceDescription, AgentSlashExecution.Model, AppLangResourceKind.SlashServicePrompt),
        new("/ports", false, null, AppLangResourceKind.SlashPortsDescription, AgentSlashExecution.Model, AppLangResourceKind.SlashPortsPrompt),
        new("/disk", false, null, AppLangResourceKind.SlashDiskDescription, AgentSlashExecution.Model, AppLangResourceKind.SlashDiskPrompt),
        new("/docker", false, null, AppLangResourceKind.SlashDockerDescription, AgentSlashExecution.Model, AppLangResourceKind.SlashDockerPrompt),
        Clear,
    ];

    internal static AgentSlashSuggestion[] GetSuggestions(string? input)
    {
        if (input?.StartsWith('/') != true || input.Any(char.IsWhiteSpace))
        {
            return [];
        }

        var keyword = input[1..];
        return
        [
            .. Commands.Select(command =>
            {
                return new AgentSlashSuggestion(
                    command,
                    command.ParameterHint is { } hint ? AppLangResources.Get(hint) : string.Empty,
                    AppLangResources.Get(command.Description));
            })
                .Where(suggestion =>
                {
                    return suggestion.Command.Text.AsSpan(1).Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                        suggestion.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                        suggestion.ParameterHint.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(suggestion =>
                {
                    var text = suggestion.Command.Text;
                    if (string.Equals(text, input, StringComparison.OrdinalIgnoreCase))
                    {
                        return 0;
                    }

                    return text.StartsWith(input, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                }),
        ];
    }

    internal static ParsedAgentSlashCommand? Parse(string input)
    {
        if (!input.StartsWith('/'))
        {
            return null;
        }

        var (name, arguments) = SplitFirstWord(input);
        var command = Commands.FirstOrDefault(candidate => string.Equals(candidate.Text, name, StringComparison.OrdinalIgnoreCase));
        if (command is null)
        {
            return new(name, null, string.Empty, string.Empty, AppLangResourceKind.SlashUnknownCommand);
        }

        if (command.RequiresArgument)
        {
            var (target, notes) = SplitFirstWord(arguments);
            AppLangResourceKind? requiredArgumentError = target.Length == 0 ? AppLangResourceKind.SlashRequiredArgument : null;
            return new(name, command, target, notes, requiredArgumentError);
        }

        var hasUnexpectedArgument = command.Execution == AgentSlashExecution.ClearChat && arguments.Length > 0;
        AppLangResourceKind? unexpectedArgumentError = hasUnexpectedArgument ? AppLangResourceKind.SlashUnexpectedArgument : null;
        return new(name, command, string.Empty, arguments, unexpectedArgumentError);
    }

    private static (string Word, string Remainder) SplitFirstWord(string text)
    {
        var end = 0;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return (text[..end], text[end..].TrimStart());
    }
}
