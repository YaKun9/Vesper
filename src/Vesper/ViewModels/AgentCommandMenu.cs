using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Services;

namespace Vesper.ViewModels;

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
    public partial IReadOnlyList<AgentSlashSuggestion> Items { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UnavailableReason))]
    public partial int Index { get; private set; } = -1;

    public bool IsOpen => Items.Count > 0;

    public string Hint => _hint is { } hint ? AppLangResources.Get(hint) : string.Empty;

    public string UnavailableReason => Selected?.UnavailableReason ?? string.Empty;

    public string FileError => AgentSlashCommands.CommandFileError;

    private AgentSlashSuggestion? Selected => IsOpen ? Items[Math.Clamp(Index, 0, Items.Count - 1)] : null;

    internal void InputChanged(string input, bool restore = false)
    {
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
            Update(_query, Selected?.Command.Id);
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

    internal void Complete(AgentSlashCommand? choice = null)
    {
        var command = choice ?? Selected?.Command;
        if (command is null)
        {
            return;
        }

        var text = command.ParameterHint.HasValue ? command.Text + " " : command.Text;
        _composer.Prompt = text;
        Dismiss();
        _composer.SelectText(text.Length, text.Length);
    }

    private void Update(string query, string? selected = null)
    {
        _query = query;
        var rows = AgentSlashCommands.GetSuggestions(query);
        var index = 0;
        for (var i = 0; i < rows.Length; i++)
        {
            var command = rows[i].Command;
            if (command.Id == selected)
            {
                index = i;
            }
            if (_composer.Unavailable(command) is { } reason)
            {
                rows[i] = rows[i] with { UnavailableReason = AppLangResources.Get(reason) };
            }
        }
        Items = rows;
        Index = rows.Length == 0 ? -1 : index;
    }
}
