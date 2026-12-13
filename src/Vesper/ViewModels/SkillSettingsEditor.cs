using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Skills;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

public sealed partial class SkillSettingsEditor : ObservableObject
{
    internal SkillSettingsEditor(SkillCatalog catalog)
    {
        Catalog = catalog;
        Catalog.Open();
        Refresh();
    }

    [ObservableProperty]
    public partial bool Busy { get; internal set; }

    [ObservableProperty]
    public partial string? Error { get; internal set; }

    [ObservableProperty]
    public partial IReadOnlyList<SkillDescriptor> Items { get; private set; } = [];

    [ObservableProperty]
    public partial SkillDescriptor? Selected { get; set; }

    public bool CanImport => Catalog.Error is null;
    internal SkillCatalog Catalog { get; }

    internal static string Describe(SkillDescriptor item, SkillDescriptor? previous)
    {
        var preview = AppLangResources.Format(SkillReview, item.Name, item.VersionLabel, item.Description, item.ToolsLabel, item.Documents.Length - 1);
        if (previous is null)
        {
            return preview;
        }
        var old = previous.Documents.ToDictionary(doc => doc.Path, StringComparer.Ordinal);
        var changed = item.Documents.Where(doc => old.GetValueOrDefault(doc.Path) != doc).Select(doc => doc.Path);
        var removed = old.Keys.Except(item.Documents.Select(doc => doc.Path), StringComparer.Ordinal);
        var changes = changed.Concat(removed).ToArray();
        if (changes.Length == 0 && previous.Source == item.Source)
        {
            throw new InvalidDataException(AppLangResources.Get(SkillNoChanges));
        }
        var files = changes.Length == 0 ? AppLangResources.Get(SkillSource) : string.Join(", ", changes.Take(4));
        if (changes.Length > 4)
        {
            files = AppLangResources.Format(SkillMoreFiles, files, changes.Length);
        }
        return AppLangResources.Format(SkillReviewChanges, previous.VersionLabel, item.VersionLabel, files, preview);
    }

    internal void Refresh(Guid? select = null)
    {
        var id = select ?? Selected?.Id;
        Items = Catalog.Items;
        Selected = Items.Count == 0 ? null : Items.FirstOrDefault(item => item.Id == id) ?? Items[0];
        Error = Catalog.Error;
        OnPropertyChanged(nameof(CanImport));
    }
}
