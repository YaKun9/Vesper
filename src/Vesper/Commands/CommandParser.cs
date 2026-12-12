using Vesper.Localization;
using Vesper.Services;

namespace Vesper.Commands;

/// <summary>只按完整名称或别名解析。候选排序不参与执行。</summary>
internal static class CommandParser
{
    internal static ParsedAgentSlashCommand? Parse(string input, Dictionary<string, AgentSlashCommand> names)
    {
        if (!input.StartsWith('/'))
        {
            return null;
        }

        var (name, arguments) = SplitFirstWord(input);
        if (!names.TryGetValue(name, out var command))
        {
            return new(name, null, string.Empty, string.Empty, AppLangResourceKind.SlashUnknownCommand);
        }
        if (command.RequiresArgument)
        {
            var (target, notes) = SplitFirstWord(arguments);
            AppLangResourceKind? error = target switch
            {
                "" => AppLangResourceKind.SlashRequiredArgument,
                _ when !ReadOnlyChecks.IsServiceUnit(target) => AppLangResourceKind.SlashInvalidService,
                _ => null,
            };
            return new(name, command, target, notes, error);
        }

        AppLangResourceKind? unexpected = !command.AllowNotes && arguments.Length > 0 ? AppLangResourceKind.SlashUnexpectedArgument : null;
        return new(name, command, string.Empty, arguments, unexpected);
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
