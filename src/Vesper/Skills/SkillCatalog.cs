using System.Text.Json;
using Vesper.Localization;
using Vesper.Utilities;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Skills;

/// <summary>应用共享的已发布技能索引。浏览与搜索不触及正文和参考文件。</summary>
internal sealed class SkillCatalog
{
    private readonly SkillStore _store;
    private readonly Dictionary<Guid, int> _leases = [];
    private readonly Dictionary<Guid, SkillDescriptor> _retired = [];
    private SkillIndex? _index;

    internal SkillCatalog() : this(Path.Combine(AppPaths.LocalDataDirectory, "skills")) { }

    internal SkillCatalog(string directory) => _store = new SkillStore(directory);

    internal event Action? Changed;

    internal IReadOnlyList<SkillDescriptor> Items => _index?.Items ?? [];
    internal IReadOnlyList<SkillDescriptor> Enabled { get; private set; } = [];
    internal string? Error { get; private set; }

    internal void Open()
    {
        if (_index is null && Error is null)
        {
            Reload();
        }
    }

    internal void Reload()
    {
        try
        {
            Publish(_store.Load());
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            _index = null;
            Enabled = [];
            Error = AppLangResources.Get(SkillInvalidIndex);
            Changed?.Invoke();
        }
    }

    internal async Task<SkillPackage> InspectAsync(string path, SkillDescriptor? previous)
    {
        var package = await Task.Run(() => SkillPackage.Inspect(path, previous));
        if (Items.Any(item => item.Name.EqualsIgnoreCase(package.Skill.Name) && item.Id != previous?.Id))
        {
            throw new InvalidDataException(AppLangResources.Get(SkillNameConflict));
        }
        return package;
    }

    internal Task ImportAsync(SkillPackage package, SkillDescriptor? previous) => ChangeAsync(previous, package.Skill, package);

    internal Task SetEnabledAsync(SkillDescriptor skill, bool enabled) => ChangeAsync(skill, skill with { Enabled = enabled }, null);

    internal Task RemoveAsync(SkillDescriptor skill) => ChangeAsync(skill, null, null);

    internal SkillDescriptor? Find(Guid id) => Enabled.FirstOrDefault(item => item.Id == id);

    internal void Acquire(SkillDescriptor skill) => _leases[skill.Revision] = _leases.GetValueOrDefault(skill.Revision) + 1;

    internal void Release(SkillDescriptor skill)
    {
        if (--_leases[skill.Revision] != 0)
        {
            return;
        }
        _leases.Remove(skill.Revision);
        if (_retired.Remove(skill.Revision, out var retired))
        {
            _store.Retire(retired);
        }
    }

    internal string Load(SkillDescriptor skill, SkillDocument document) => _store.Read(skill, document);

    private async Task ChangeAsync(SkillDescriptor? previous, SkillDescriptor? next, SkillPackage? package)
    {
        var original = _index ?? throw new InvalidDataException(AppLangResources.Get(SkillInvalidIndex));
        var items = new List<SkillDescriptor>(original.Items);
        if (previous is null)
        {
            if (items.Exists(entry => entry.Name.EqualsIgnoreCase(next!.Name)))
            {
                throw new InvalidDataException(AppLangResources.Get(SkillNameConflict));
            }
            items.Add(next!);
        }
        else
        {
            var index = items.IndexOf(previous);
            if (index < 0)
            {
                throw new IOException(AppLangResources.Get(SkillIndexChanged));
            }
            if (next is null)
            {
                items.RemoveAt(index);
            }
            else
            {
                items[index] = next;
            }
        }

        var published = await Task.Run(() => _store.Save(original, [.. items], package));
        Publish(published);
        if (previous is not null && previous.Revision != next?.Revision)
        {
            if (_leases.ContainsKey(previous.Revision))
            {
                _retired.Add(previous.Revision, previous);
            }
            else
            {
                await Task.Run(() => _store.Retire(previous));
            }
        }
    }

    private void Publish(SkillIndex snapshot)
    {
        Error = null;
        _index = snapshot;
        Enabled = [.. snapshot.Items.Where(item => item.Enabled).OrderBy(item => item.Name, StringComparer.Ordinal)];
        Changed?.Invoke();
    }
}
