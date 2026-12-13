using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

/// <summary>当前服务的模型目录。刷新只更新候选项，用户主动启用或收藏之后才把它加入配置。</summary>
public sealed partial class AiModelDirectory : ObservableObject
{
    private readonly AiSettingsEditor _service;
    private AiModelDraft[] _rows = [];

    internal AiModelDirectory(AiSettingsEditor service)
    {
        _service = service;
        Rebuild();
        service.Items.CollectionChanged += (_, _) =>
        {
            Changed = true;
            Rebuild();
        };
        service.PropertyChanged += OnServiceChanged;
    }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool EnabledOnly { get; set; }

    [ObservableProperty]
    public partial AiModelDraft[] Visible { get; private set; } = [];

    [ObservableProperty]
    public partial AiDefaultOption[] Options { get; private set; } = [];

    [ObservableProperty]
    public partial string SearchDefault { get; set; } = string.Empty;

    public string Count => AppLangResources.Format(ModelListCount, _rows.Count(model => model.Enabled), _rows.Length);
    public string Empty => AppLangResources.Get(_rows.Length == 0 ? ModelEmptyDirectory : ModelEmpty);
    public AiModelRef? Default { get; private set; } = AppSettings.Current.Ai.DefaultModel;
    public string DefaultName => Default is null ? AppLangResources.Get(CatalogNoDefault) : DisplayDefault();
    public string DefaultId => Default?.ModelId ?? string.Empty;
    internal bool Changed { get; private set; }

    internal void Choose(AiDefaultOption option)
    {
        Default = option.Reference;
        _service.SetStatus(null);
        OnPropertyChanged(nameof(Default));
        OnPropertyChanged(nameof(DefaultId));
        OnPropertyChanged(nameof(DefaultName));
    }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(Empty));
        RefreshDefaults();
    }

    partial void OnQueryChanged(string value) => Filter();

    partial void OnEnabledOnlyChanged(bool value) => Filter();

    partial void OnSearchDefaultChanged(string value) => RefreshDefaults();

    private void OnServiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AiSettingsEditor.Models):
                Rebuild();
                break;
            case nameof(AiSettingsEditor.Name):
            case nameof(AiSettingsEditor.ApiKey):
            case nameof(AiSettingsEditor.Endpoint):
            case nameof(AiSettingsEditor.Protocol):
            case nameof(AiSettingsEditor.Enabled):
                Changed = true;
                RefreshDefaults();
                break;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        var item = (AiModelDraft)sender!;
        if (e.PropertyName is nameof(AiModelDraft.DisplayName) or nameof(AiModelDraft.ReasoningTip) or nameof(AiModelDraft.EffortOptions))
        {
            return;
        }
        Changed = true;
        if (!item.Included)
        {
            _service.Items.Add(item);
            return;
        }
        if (e.PropertyName is nameof(AiModelDraft.Enabled) or nameof(AiModelDraft.Alias))
        {
            OnPropertyChanged(nameof(Count));
            RefreshDefaults();
            if (EnabledOnly || Query.HasValue())
            {
                Filter();
            }
        }
    }

    private void Rebuild()
    {
        foreach (var previous in _rows)
        {
            previous.PropertyChanged -= OnModelChanged;
        }
        var added = _service.Items.Select(item => item.ModelId).ToHashSet(StringComparer.Ordinal);
        var available = _service.Models.Where(model => !added.Contains(model.ModelId)).Select(model => new AiModelDraft(model));
        _rows = [.. _service.Items, .. available];
        for (var index = 0; index < _rows.Length; index++)
        {
            var row = _rows[index];
            row.Included = index < _service.Items.Count;
            row.CanMoveUp = row.Included && index > 0;
            row.CanMoveDown = index < _service.Items.Count - 1;
            row.PropertyChanged += OnModelChanged;
        }
        Filter();
        RefreshLanguage();
    }

    private void Filter()
    {
        var query = Query.Trim();
        if (query.IsEmpty() && !EnabledOnly)
        {
            Visible = _rows;
            return;
        }
        Visible = [.. _rows.Where(item => (!EnabledOnly || item.Enabled) && (item.DisplayName.ContainsIgnoreCase(query) || item.ModelId.ContainsIgnoreCase(query)))];
    }

    private string DisplayDefault()
    {
        var selected = Default!;
        if (selected.ServiceId == _service.ServiceId)
        {
            return _service.Items.FirstOrDefault(m => m.ModelId == selected.ModelId)?.DisplayName ?? selected.ModelId;
        }
        var service = AppSettings.Current.Ai.Services.Single(s => s.ServiceId == selected.ServiceId);
        var model = service.Models.Single(m => m.ModelId == selected.ModelId);
        return $"{service.Name} · {model.DisplayName}";
    }

    private void RefreshDefaults()
    {
        var options = new List<AiDefaultOption> { new(null, AppLangResources.Get(CatalogNoDefault)) };
        if (_service.IsReady)
        {
            foreach (var model in _service.Items.Where(m => m.Enabled))
            {
                options.Add(new AiDefaultOption(new AiModelRef(_service.ServiceId, model.ModelId), model.DisplayName));
            }
        }
        foreach (var service in AppSettings.Current.Ai.Services.Where(s => s.ServiceId != _service.ServiceId && s.Enabled && s.Configured))
        {
            foreach (var model in service.Models.Where(m => m.Enabled))
            {
                options.Add(new AiDefaultOption(new AiModelRef(service.ServiceId, model.ModelId), $"{service.Name} · {model.DisplayName}"));
            }
        }
        var query = SearchDefault.Trim();
        Options = [.. options.Where(o => o.Label.ContainsIgnoreCase(query) || o.Reference?.ModelId.ContainsIgnoreCase(query) == true)];
        OnPropertyChanged(nameof(DefaultName));
    }
}
