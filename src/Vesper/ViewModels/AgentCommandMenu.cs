using CommunityToolkit.Mvvm.ComponentModel;
using TKCode.Arc.Icons.Lucide;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Skills;

namespace Vesper.ViewModels;

/// <summary>指令和技能共用候选展示，身份、补全动作及权限语义分别处理。</summary>
public sealed record AgentMenuEntry(string Text, LucideIconKind Icon, string Description, string Group, bool IsGroupStart, string UnavailableReason)
{
    internal AgentSlashCommand? Command { get; init; }
    internal SkillDescriptor? Skill { get; init; }
    internal string Id => Command?.Id ?? Skill!.Id.ToString("N");
}

/// <summary>候选选择只能修改草稿。精确提交仍由同一解析器处理，不能让排序决定执行目标。</summary>
public sealed partial class AgentCommandMenu : ObservableObject
{
    private readonly AgentComposerViewModel _composer;
    private string? _query;
    private AppLangResourceKind? _hint;

    internal AgentCommandMenu(AgentComposerViewModel composer)
    {
        _composer = composer;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(UnavailableReason))]
    public partial IReadOnlyList<AgentMenuEntry> Items { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnavailableReason))]
    public partial int Index { get; private set; } = -1;

    public bool IsOpen => Items.Count > 0;

    public string Hint => _hint is { } hint ? AppLangResources.Get(hint) : string.Empty;

    public string UnavailableReason => Selected?.UnavailableReason ?? string.Empty;

    public string FileError => _composer.Skills.CatalogError ?? AgentSlashCommands.CommandFileError;

    private AgentMenuEntry? Selected => IsOpen ? Items[Math.Clamp(Index, 0, Items.Count - 1)] : null;

    internal void InputChanged(string input, bool restore = false)
    {
        _composer.Skills.Preview(input);
        var slash = input.StartsWith('/');
        var hasArgument = slash && input.Any(char.IsWhiteSpace);
        AppLangResourceKind? hint = null;
        if (hasArgument)
        {
            hint = AgentSlashCommands.Parse(input) switch
            {
                { Error: AppLangResourceKind.SlashInvalidService } => AppLangResourceKind.SlashInvalidService,
                { Command.RequiresArgument: true } => AppLangResourceKind.ComposerServiceHint,
                { Command.ParameterHint: { } optional, Notes.Length: 0 } => optional,
                _ => null,
            };
        }
        if (_hint != hint)
        {
            _hint = hint;
            OnPropertyChanged(nameof(Hint));
        }

        if (restore || !slash || hasArgument)
        {
            Dismiss();
            return;
        }

        Update(input);
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(FileError));
        OnPropertyChanged(nameof(Hint));
        if (_query is not null)
        {
            Update(_query, Selected?.Id);
        }
    }

    internal void Dismiss()
    {
        _query = null;
        if (IsOpen)
        {
            Items = [];
            Index = -1;
        }
    }

    internal void Move(int step)
    {
        Index = (Index + step + Items.Count) % Items.Count;
    }

    internal void Complete(AgentMenuEntry? choice = null)
    {
        var entry = choice ?? Selected;
        if (entry is null)
        {
            return;
        }

        var text = string.Empty;
        if (entry.Skill is { } skill)
        {
            _composer.Skills.Add(skill);
        }
        else
        {
            var command = entry.Command!;
            text = command.ParameterHint.HasValue ? command.Text + " " : command.Text;
        }
        _composer.Prompt = text;
        Dismiss();
        _composer.SelectText(text.Length, text.Length);
    }

    private void Update(string query, string? selected = null)
    {
        _query = query;
        var commands = AgentSlashCommands.GetSuggestions(query);
        var rows = new List<AgentMenuEntry>(commands.Length);
        foreach (var item in commands)
        {
            var command = item.Command;
            var error = _composer.Unavailable(command) is { } reason ? AppLangResources.Get(reason) : string.Empty;
            rows.Add(new AgentMenuEntry(command.Text, command.Icon, item.Description, item.Group, item.IsGroupStart, error) { Command = command });
        }

        var group = AppLangResources.Get(AppLangResourceKind.SkillsTitle);
        var first = true;
        foreach (var skill in _composer.Skills.Search(query[1..]))
        {
            rows.Add(new AgentMenuEntry($"/{skill.Name}", LucideIconKind.Sparkles, skill.Description, group, first, string.Empty) { Skill = skill });
            first = false;
        }
        OnPropertyChanged(nameof(FileError));
        Items = rows;
        Index = rows.Count == 0 ? -1 : Math.Max(0, rows.FindIndex(item => item.Id == selected));
    }
}
