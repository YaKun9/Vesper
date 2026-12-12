using TKCode.Arc.Localization;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.Commands;

/// <summary>
/// 仅在成功保存或显式重载后切换快照。名称索引和本地化候选只在目录、排序或语言发生变化时重建。
/// </summary>
internal sealed class CommandRegistry
{
    private const int RecentLimit = 5;
    private readonly AppSettings _settings;
    private readonly CommandStore _store;
    private readonly Dictionary<string, AgentSlashCommand> _builtins;
    private readonly Dictionary<string, AgentSlashCommand> _names = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly Dictionary<string, AgentSlashCommand> _active = [with(StringComparer.Ordinal)];
    private LanguageTag? _language;
    private AgentSlashSuggestion[] _menu = [];

    internal CommandRegistry(string path, AppSettings settings)
    {
        _settings = settings;
        _builtins = CommandManifest.Load().ToDictionary(command => command.Id, StringComparer.Ordinal);
        var reserved = new HashSet<string>(_builtins.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var command in _builtins.Values)
        {
            reserved.Add(command.Text[1..]);
            reserved.UnionWith(command.Aliases);
        }
        _store = new CommandStore(path, reserved);
    }

    internal event Action? Changed;

    internal CommandSnapshot Snapshot { get; private set; } = null!;
    internal IEnumerable<AgentSlashCommand> Builtins => _builtins.Values;
    internal IReadOnlyList<string> Pinned => _settings.CommandPreferences.Pinned;
    internal string FileError
    {
        get
        {
            if (Snapshot.Issues.Length == 0)
            {
                return string.Empty;
            }
            return AppLangResources.Get(Snapshot.Active.Length > 0 ? AppLangResourceKind.SlashEntryWarning : AppLangResourceKind.SlashFileWarning);
        }
    }

    internal AgentSlashCommand Builtin(string id) => _builtins[id];
    internal void Reload() => Publish(_store.Load());

    internal async Task SaveAsync(CommandSnapshot original, CommandTemplate[] templates)
    {
        var snapshot = await Task.Run(() => _store.Save(original, templates));
        Publish(snapshot);
    }

    internal void RecordUse(AgentSlashCommand command)
    {
        var recent = _settings.CommandPreferences.Recent;
        if (recent.Count > 0 && recent[0].EqualsOrdinal(command.Id))
        {
            return;
        }
        recent.Remove(command.Id);
        recent.Insert(0, command.Id);
        if (recent.Count > RecentLimit)
        {
            recent.RemoveRange(RecentLimit, recent.Count - RecentLimit);
        }
        SavePreferences();
    }

    internal void SetPinned(IReadOnlyList<string> ids)
    {
        var pinned = _settings.CommandPreferences.Pinned;
        pinned.Clear();
        pinned.AddRange(ids);
        SavePreferences();
    }

    internal ParsedAgentSlashCommand? Parse(string input) => CommandParser.Parse(input, _names);

    internal AgentSlashSuggestion[] GetSuggestions(string? input)
    {
        if (input?.StartsWith('/') != true)
        {
            return [];
        }
        foreach (var character in input)
        {
            if (char.IsWhiteSpace(character))
            {
                return [];
            }
        }
        if (_language != ArcLanguage.Current)
        {
            _menu = CreateMenu();
            _language = ArcLanguage.Current;
        }
        if (input.Length == 1)
        {
            return [.. _menu];
        }

        // 先精确名称，再前缀，再描述、参数、关键词等模糊匹配。同等级保留用户排序。
        var query = input.AsSpan(1);
        var hits = new List<AgentSlashSuggestion>();
        var exact = _names.GetValueOrDefault(input);
        List<AgentSlashSuggestion>? partial = null;
        foreach (var item in _menu)
        {
            var command = item.Command;
            if (command == exact)
            {
                hits.Insert(0, item);
            }
            else if (command.Text.StartsWithIgnoreCase(input) || HasAlias(command, query, prefix: true))
            {
                hits.Add(item);
            }
            else if (command.Text.AsSpan(1).ContainsIgnoreCase(query) || item.Description.AsSpan().ContainsIgnoreCase(query) || item.ParameterHint.AsSpan().ContainsIgnoreCase(query) || item.Keywords.AsSpan().ContainsIgnoreCase(query) || HasAlias(command, query, prefix: false))
            {
                (partial ??= []).Add(item);
            }
        }
        if (partial is not null)
        {
            hits.AddRange(partial);
        }
        return Group(hits);
    }

    private static bool HasAlias(AgentSlashCommand command, ReadOnlySpan<char> query, bool prefix)
    {
        foreach (var alias in command.Aliases)
        {
            if (prefix ? alias.AsSpan().StartsWith(query, StringComparison.OrdinalIgnoreCase) : alias.AsSpan().ContainsIgnoreCase(query))
            {
                return true;
            }
        }
        return false;
    }

    private static AgentSlashSuggestion[] Group(List<AgentSlashSuggestion> items)
    {
        var result = new AgentSlashSuggestion[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var start = i == 0 || !items[i].Group.EqualsOrdinal(items[i - 1].Group);
            result[i] = start == items[i].IsGroupStart ? items[i] : items[i] with { IsGroupStart = start };
        }
        return result;
    }

    private AgentSlashSuggestion[] CreateMenu()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<AgentSlashSuggestion>(_active.Count);
        Add(Pinned, AppLangResourceKind.SlashPinned);
        Add(_settings.CommandPreferences.Recent, AppLangResourceKind.SlashRecent);
        Add(_active.Keys.OrderBy(id => _active[id].Category), null);
        return Group(items);

        void Add(IEnumerable<string> ids, AppLangResourceKind? group)
        {
            foreach (var id in ids)
            {
                if (!_active.TryGetValue(id, out var command) || !seen.Add(id))
                {
                    continue;
                }
                var parameter = command.ParameterHint is { } hint ? AppLangResources.Get(hint) : string.Empty;
                items.Add(new AgentSlashSuggestion(command, parameter, command.Description, AppLangResources.Get(group ?? command.Category)));
            }
        }
    }

    private void Publish(CommandSnapshot snapshot)
    {
        _names.Clear();
        _active.Clear();
        foreach (var command in Builtins.Concat(snapshot.Active))
        {
            _active.Add(command.Id, command);
            _names.Add(command.Text, command);
            foreach (var alias in command.Aliases)
            {
                _names.Add($"/{alias}", command);
            }
        }
        Snapshot = snapshot;
        _menu = [];
        _language = null;
        Changed?.Invoke();
    }

    private void SavePreferences()
    {
        _settings.TrySavePreferences();
        _language = null;
        Changed?.Invoke();
    }
}
