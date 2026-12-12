using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TKCode.Arc.Icons.Lucide;
using Vesper.Commands;
using Vesper.Localization;
using Vesper.Services;

namespace Vesper.ViewModels;

public sealed record CommandIcon(LucideIconKind Kind);

public sealed partial class CommandSettingsItem : ObservableObject
{
    private readonly Guid _id;
    private readonly AgentSlashCommand? _builtin;

    internal CommandSettingsItem(AgentSlashCommand builtin)
    {
        _builtin = builtin;
        Id = builtin.Id;
        Name = builtin.Text[1..];
        Icon = new CommandIcon(builtin.Icon);
        Enabled = true;
    }

    internal CommandSettingsItem(CommandTemplate template)
    {
        _id = template.Id;
        Id = _id.ToString();
        Name = template.Name;
        Description = template.Description;
        Prompt = template.Prompt;
        Icon = CommandSettingsEditor.Icons.FirstOrDefault(icon => icon.Kind.ToString().EqualsOrdinal(template.Icon));
        Enabled = template.Enabled;
    }

    public string Id { get; }
    public bool IsCustom => _builtin is null;
    public string Label => $"/{Name}";
    public string Usage => _builtin?.Description ?? string.Empty;
    public string Example => _builtin is { RequiresArgument: true } ? $"{Label} nginx" : Label;
    public string Signature => _builtin?.ParameterHint is { } hint ? $"{Label} {AppLangResources.Get(hint)}" : Label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    public partial string? Name { get; set; }

    [ObservableProperty]
    public partial string? Description { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? Prompt { get; set; } = string.Empty;

    [ObservableProperty]
    public partial CommandIcon? Icon { get; set; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    public partial bool IsPinned { get; internal set; }

    internal CommandTemplate ToTemplate() => new(_id, Name ?? string.Empty, Description ?? string.Empty, Icon?.Kind.ToString() ?? string.Empty, Prompt ?? string.Empty, Enabled);

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(Usage));
        OnPropertyChanged(nameof(Signature));
    }
}

/// <summary>设置窗口独立持有编辑稿。显式保存前不改注册表、历史或磁盘。</summary>
public sealed partial class CommandSettingsEditor : ObservableObject
{
    private readonly CommandRegistry _registry;
    private readonly List<CommandSettingsItem> _templates = [];
    private CommandSnapshot _original = null!;

    internal CommandSettingsEditor(CommandRegistry registry)
    {
        _registry = registry;
        Reset();
    }

    public static IReadOnlyList<CommandIcon> Icons { get; } = [.. CommandManifest.Icons.Select(kind => new CommandIcon(kind))];

    public ObservableCollection<CommandSettingsItem> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMoveUp))]
    [NotifyPropertyChangedFor(nameof(CanMoveDown))]
    public partial CommandSettingsItem? Selected { get; set; }

    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsDirty { get; private set; }

    [ObservableProperty]
    public partial bool Saved { get; private set; }

    public bool CanEdit => _original.CanEdit;
    public bool CanMoveUp => Selected is { IsPinned: true } && Items.IndexOf(Selected) > 0;
    public bool CanMoveDown => Selected is { IsPinned: true } && Items.ElementAtOrDefault(Items.IndexOf(Selected) + 1) is { IsPinned: true };

    internal void RefreshLanguage()
    {
        foreach (var item in Items)
        {
            item.RefreshLanguage();
        }
        if (!IsDirty)
        {
            Error = _original.ErrorText;
        }
    }

    internal void Reload()
    {
        _registry.Reload();
        Reset();
    }

    internal void Remove(CommandSettingsItem item)
    {
        var index = Items.IndexOf(item);
        item.PropertyChanged -= OnItemChanged;
        Items.Remove(item);
        _templates.Remove(item);
        Selected = Items[Math.Min(index, Items.Count - 1)];
        MarkDirty();
    }

    private void Reset(string? selection = null)
    {
        _original = _registry.Snapshot;
        _templates.Clear();
        foreach (var template in _original.Templates)
        {
            if (template is not null)
            {
                _templates.Add(new CommandSettingsItem(template));
            }
        }

        Items.Clear();
        var pinned = _registry.Pinned;
        var ranking = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in pinned)
        {
            ranking.TryAdd(id, ranking.Count);
        }
        var rows = _templates.Concat(_registry.Builtins.Select(command => new CommandSettingsItem(command)));
        foreach (var item in rows.OrderBy(item => ranking.GetValueOrDefault(item.Id, int.MaxValue)))
        {
            item.IsPinned = ranking.ContainsKey(item.Id);
            item.PropertyChanged += OnItemChanged;
            Items.Add(item);
        }
        Selected = Items.FirstOrDefault(item => item.Id.EqualsOrdinal(selection)) ?? Items[0];
        IsDirty = false;
        Saved = false;
        Error = _original.ErrorText;
        OnPropertyChanged(nameof(CanEdit));
    }

    private void MarkDirty()
    {
        IsDirty = true;
        Saved = false;
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CommandSettingsItem.Name) or nameof(CommandSettingsItem.Prompt) or nameof(CommandSettingsItem.Description) or nameof(CommandSettingsItem.Icon) or nameof(CommandSettingsItem.Enabled))
        {
            MarkDirty();
        }
    }

    [RelayCommand]
    private void Add()
    {
        var item = new CommandSettingsItem(new CommandTemplate(Guid.NewGuid(), string.Empty, string.Empty, Icons[0].Kind.ToString(), string.Empty, true));
        item.PropertyChanged += OnItemChanged;
        _templates.Add(item);
        Items.Add(item);
        Selected = item;
        MarkDirty();
    }

    [RelayCommand]
    private void TogglePin()
    {
        var item = Selected!;
        var index = Items.TakeWhile(row => row.IsPinned).Count();
        item.IsPinned = !item.IsPinned;
        Items.Move(Items.IndexOf(item), item.IsPinned ? index : index - 1);
        Selected = item;
        MarkDirty();
    }

    [RelayCommand]
    private void MoveUp() => Move(-1);

    [RelayCommand]
    private void MoveDown() => Move(1);

    private void Move(int direction)
    {
        var item = Selected!;
        var index = Items.IndexOf(item);
        Items.Move(index, index + direction);
        Selected = item;
        MarkDirty();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var selection = Selected!.Id;
        var templates = _templates.Select(item => item.ToTemplate()).ToArray();
        var pinned = Items.Where(item => item.IsPinned).Select(item => item.Id).ToArray();
        if (CanEdit && !templates.SequenceEqual(_original.Templates))
        {
            try
            {
                await _registry.SaveAsync(_original, templates);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Error = e.Message;
                return;
            }
        }
        if (!pinned.SequenceEqual(_registry.Pinned))
        {
            _registry.SetPinned(pinned);
        }
        Reset(selection);
        Saved = true;
    }
}
