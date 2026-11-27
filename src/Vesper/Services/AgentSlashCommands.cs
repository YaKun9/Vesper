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

/// <summary>
/// 运维 AI 输入框斜杠命令目录，统一提供补全候选筛选（<see cref="GetSuggestions"/>）与提交期语法解析（<see cref="Parse"/>），
/// 保证菜单展示、快捷触发与参数校验共用同一份命令定义。
/// </summary>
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

    /// <summary>
    /// 按当前输入返回斜杠补全候选列表。
    /// </summary>
    /// <remarks>
    /// 仅在输入以 <c>/</c> 开头且不含任何空白字符时触发（键入空格进入参数阶段即收起菜单）。
    /// 使用去掉前导 <c>/</c> 的关键字对命令名、本地化描述和参数提示做大小写不敏感子串匹配，并按三级优先级稳定排序
    /// （同级保留 <c>Commands</c> 声明顺序）：<c>0</c> 命令全名精确匹配 → <c>1</c> 命令名前缀匹配 → <c>2</c> 其余子串/描述/参数提示命中。
    /// </remarks>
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

    /// <summary>
    /// 解析已提交的斜杠命令文本；非 <c>/</c> 开头返回 <see langword="null"/>，交由普通自然语言提示词路径处理。
    /// </summary>
    /// <remarks>
    /// 以首个空白字符切分命令名与剩余文本，命令名大小写不敏感匹配：
    /// <list type="bullet">
    /// <item>未命中已知命令时返回 <see cref="AppLangResourceKind.SlashUnknownCommand"/> 错误，不降级为普通消息发送。</item>
    /// <item><see cref="AgentSlashCommand.RequiresArgument"/> 为 <see langword="true"/> 时，再切出第一个词作为必填目标，其余作为补充说明；缺目标报错。</item>
    /// <item><see cref="AgentSlashExecution.ClearChat"/> 拒绝任何多余参数；其余无必填参数的模型命令将剩余文本整体作为补充说明拼入提示词。</item>
    /// </list>
    /// </remarks>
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
