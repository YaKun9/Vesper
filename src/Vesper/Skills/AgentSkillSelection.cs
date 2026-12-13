using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Services;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Skills;

public sealed record SelectedSkill(Guid Id, string Name, bool Automatic);

/// <summary>选择跟随对话，草稿只预览匹配项。提交时固定版本，禁用或移除时立即清理用过这些材料的上下文。</summary>
public sealed partial class AgentSkillSelection : ObservableObject, IDisposable
{
    private readonly AgentConversation _owner;
    private readonly SkillCatalog _catalog;
    private readonly HashSet<Guid> _manual;
    private readonly HashSet<Guid> _excluded;
    private SkillDescriptor[] _turn = [];
    private string _draft = string.Empty;
    private int _remainingBytes;
    private bool _automatic;
    private bool _disposed;

    internal AgentSkillSelection(AgentConversation owner, SkillPreferences? saved)
    {
        _owner = owner;
        _catalog = owner.Manager.Skills;
        _manual = [.. saved?.Selected ?? []];
        _excluded = [.. saved?.Excluded ?? []];
        _automatic = saved?.AutoMatch == true;
        _catalog.Changed += OnCatalogChanged;
    }

    [ObservableProperty]
    public partial SelectedSkill[] Items { get; private set; } = [];

    [ObservableProperty]
    public partial string? Warning { get; private set; }

    public bool Automatic
    {
        get => _automatic;
        set
        {
            if (SetProperty(ref _automatic, value))
            {
                _excluded.Clear();
                UpdateSelection();
            }
        }
    }

    public bool HasSkills => _catalog.Enabled.Count > 0;

    internal SkillPreferences? Preferences => _manual.Count == 0 && !Automatic ? null : new SkillPreferences([.. _manual], Automatic, [.. _excluded]);
    internal bool HasReferences => _turn.Any(item => item.Documents.Length > 1);
    internal string? CatalogError => _catalog.Error;

    public void Dispose()
    {
        _disposed = true;
        _catalog.Changed -= OnCatalogChanged;
        Release();
    }

    internal void Reset()
    {
        Warning = null;
        _manual.Clear();
        _excluded.Clear();
        Release();
        Refresh();
    }

    internal void Preview(string input)
    {
        _draft = input;
        if (Automatic || _manual.Count != 0)
        {
            _catalog.Open();
            Refresh();
        }
    }

    internal IEnumerable<SkillDescriptor> Search(string query)
    {
        _catalog.Open();
        return _catalog.Enabled.Where(skill => skill.Name.ContainsIgnoreCase(query) || skill.Description.ContainsIgnoreCase(query));
    }

    internal void Add(SkillDescriptor skill)
    {
        if (_catalog.Find(skill.Id)?.Revision != skill.Revision)
        {
            Warning = AppLangResources.Get(SkillChanged);
            return;
        }
        Warning = null;
        _excluded.Remove(skill.Id);
        _manual.Add(skill.Id);
        UpdateSelection();
    }

    internal void Remove(Guid id)
    {
        _manual.Remove(id);
        if (Automatic)
        {
            _excluded.Add(id);
        }
        UpdateSelection();
    }

    internal void BeforeTurn(string input)
    {
        if (Automatic || _manual.Count != 0)
        {
            _catalog.Open();
        }
        var selected = Select(input);
        // 重新加载索引会创建新的文档数组。会话只在用过的技能移除或版本变更时失效。
        if (_turn.Any(previous => !selected.Any(current => current.Id == previous.Id && current.Revision == previous.Revision)))
        {
            _owner.InvalidateAgentContext();
        }
        Release();
        _turn = selected;
        _remainingBytes = SkillPackage.MaxTotalBytes;
        foreach (var skill in _turn)
        {
            _catalog.Acquire(skill);
            _remainingBytes -= skill.Documents[0].Bytes;
        }
        Warning = null;
        Refresh();
    }

    internal async Task PrepareAsync(ChatMessage message, IEnumerable<string> availableTools, CancellationToken ct)
    {
        if (_catalog.Error is { } error && (Automatic || _manual.Count != 0))
        {
            Warning = error;
            throw new InvalidOperationException(error);
        }
        if (_turn.Length == 0)
        {
            return;
        }
        if (_remainingBytes < 0)
        {
            throw new InvalidOperationException(AppLangResources.Get(SkillTooLarge));
        }

        var selected = _turn;
        var tools = availableTools.ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();
        var prompt = new StringBuilder(AppLangResources.Get(SkillPrompt));
        foreach (var item in selected)
        {
            ct.ThrowIfCancellationRequested();
            var instructions = await ReadAsync(item, item.Documents[0], ct);
            var manifest = SkillManifest.Parse(instructions, item.Name);
            prompt.AppendLine().AppendLine(AppLangResources.Format(SkillSourcePrompt, item.Name, item.VersionLabel));
            if (item.Documents.Length > 1 && tools.Contains("read_skill_reference"))
            {
                prompt.AppendLine(AppLangResources.Format(SkillReferencesPrompt, item.References));
            }
            var requirements = item.Documents.Length > 1 ? manifest.Tools.Append("read_skill_reference") : manifest.Tools;
            var unavailable = requirements.Except(tools, StringComparer.Ordinal).ToArray();
            if (unavailable.Length > 0)
            {
                var problem = AppLangResources.Format(SkillMissingTools, item.Name, string.Join(", ", unavailable));
                missing.Add(problem);
                prompt.AppendLine(problem);
            }
            prompt.AppendLine(manifest.Instructions);
        }
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_turn, selected))
        {
            throw new OperationCanceledException(ct);
        }
        if (missing.Count != 0)
        {
            Warning = string.Join('\n', missing);
        }
        prompt.AppendLine().AppendLine(AppLangResources.Get(SkillPromptEnd));
        // 普通用户内容，不交给斜杠解析器、工具注册器或权限菜单。
        message.Contents.Insert(0, new TextContent(prompt.ToString()));
    }

    internal async Task<string> ReadReferenceAsync(string skill, string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var item = _turn.FirstOrDefault(entry => entry.Name == skill);
        var file = item?.Documents.Skip(1).FirstOrDefault(reference => reference.Path == path);
        if (item is null || file is null || _catalog.Find(item.Id) is null)
        {
            throw new InvalidOperationException(AppLangResources.Get(SkillInvalidReference));
        }
        if (_remainingBytes < file.Bytes)
        {
            throw new InvalidOperationException(AppLangResources.Get(SkillTooLarge));
        }
        _remainingBytes -= file.Bytes;
        var text = await ReadAsync(item, file, ct);
        ct.ThrowIfCancellationRequested();
        if (!_turn.Contains(item))
        {
            throw new OperationCanceledException(ct);
        }
        return AppLangResources.Format(SkillReferenceResult, item.Name, path, text);
    }

    private static int Match(string input, SkillDescriptor skill)
    {
        // 按完整名称、名称片段、描述分级。ASCII 片段只匹配独立词，避免把 go 匹配到 good 一类单词。
        if (Contains(input, skill.Name))
        {
            return 3;
        }
        var name = skill.Name.AsSpan();
        foreach (var range in name.Split('-'))
        {
            var word = name[range];
            if (word.Length >= 3 && Contains(input, word))
            {
                return 2;
            }
        }
        var description = skill.Description.AsSpan();
        foreach (var range in description.SplitAny(" ,.;，。、/：\r\n"))
        {
            var term = description[range];
            if ((term.Length >= 4 || (term.Length >= 2 && !char.IsAsciiLetter(term[0]))) && Contains(input, term))
            {
                return 1;
            }
        }
        return 0;
    }

    private static bool Contains(ReadOnlySpan<char> text, ReadOnlySpan<char> term)
    {
        while (text.Length >= term.Length)
        {
            var start = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return false;
            }
            var end = start + term.Length;
            var startsWord = start == 0 || !char.IsAsciiLetterOrDigit(term[0]) || !char.IsAsciiLetterOrDigit(text[start - 1]);
            var endsWord = end == text.Length || !char.IsAsciiLetterOrDigit(term[^1]) || !char.IsAsciiLetterOrDigit(text[end]);
            if (startsWord && endsWord)
            {
                return true;
            }
            text = text[end..];
        }
        return false;
    }

    private async Task<string> ReadAsync(SkillDescriptor item, SkillDocument file, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => _catalog.Load(item, file), ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Warning = AppLangResources.Get(SkillChanged);
            throw new InvalidOperationException(Warning, ex);
        }
    }

    private void UpdateSelection()
    {
        _owner.Manager.Include(_owner);
        if (_turn.Any(item => !_manual.Contains(item.Id) && (!Automatic || _excluded.Contains(item.Id))))
        {
            Revoke();
        }
        Refresh();
        _owner.Records.Changed();
    }

    private void OnCatalogChanged()
    {
        if (_turn.Any(item => _catalog.Find(item.Id) is null))
        {
            Revoke();
        }
        if (_catalog.Error is null && _manual.RemoveWhere(id => _catalog.Find(id) is null) > 0)
        {
            _owner.Records.Changed();
        }
        OnPropertyChanged(nameof(HasSkills));
        Refresh();
    }

    private void Revoke()
    {
        _owner.InvalidateAgentContext();
        Release();
        Warning = AppLangResources.Get(SkillRevoked);
    }

    private void Release()
    {
        foreach (var item in _turn)
        {
            _catalog.Release(item);
        }
        _turn = [];
    }

    private void Refresh()
    {
        if (_disposed)
        {
            return;
        }
        var selected = _draft.IsEmpty() && _turn.Length != 0 ? _turn : Select(_draft);
        Items = [.. selected.Select(skill => new SelectedSkill(skill.Id, skill.Name, !_manual.Contains(skill.Id)))];
    }

    private SkillDescriptor[] Select(string input)
    {
        var manual = _catalog.Enabled.Where(skill => _manual.Contains(skill.Id));
        if (!Automatic || input.IsBlank())
        {
            return [.. manual];
        }
        var matches = _catalog.Enabled.Where(skill => !_manual.Contains(skill.Id) && !_excluded.Contains(skill.Id))
            .Select(skill => (Skill: skill, Score: Match(input, skill)))
            .Where(hit => hit.Score > 0)
            .OrderByDescending(hit => hit.Score)
            .Take(3)
            .ToArray();
        return [.. manual, .. matches.TakeWhile(hit => hit.Score == matches[0].Score).Select(hit => hit.Skill)];
    }
}
