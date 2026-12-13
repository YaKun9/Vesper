using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.ViewModels;

public sealed partial class AiModelDraft : ObservableObject
{
    private readonly HashSet<string> _efforts;
    private readonly HashSet<string> _disabledEfforts;
    private string[] _declaredEfforts;
    private bool _declaredContextWindow;
    private bool _declaredMaxOutputTokens;

    internal AiModelDraft(AiModelProfile model)
    {
        ModelId = model.ModelId;
        Alias = model.Alias;
        CatalogName = model.CatalogName;
        Favorite = model.Favorite;
        Enabled = model.Enabled;
        var caps = model.Capabilities;
        Images = caps.Images;
        Tools = caps.Tools;
        ContextWindow = caps.ContextWindow?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        MaxOutputTokens = caps.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        DeclaredImages = caps.DeclaredImages;
        DeclaredTools = caps.DeclaredTools;
        _declaredContextWindow = caps.DeclaredContextWindow;
        _declaredMaxOutputTokens = caps.DeclaredMaxOutputTokens;
        _declaredEfforts = caps.DeclaredReasoningEfforts;
        _disabledEfforts = new HashSet<string>(caps.DisabledReasoningEfforts, StringComparer.Ordinal);
        _efforts = new HashSet<string>(caps.ReasoningEfforts, StringComparer.Ordinal);
    }

    public string ModelId { get; }
    public string DisplayName => Alias.OrDefault(CatalogName).OrDefault(ModelId);
    public bool HasReasoning => _efforts.Count != 0;
    public string ReasoningTip => AppLangResources.Format(AppLangResourceKind.ModelReasoningLevels, string.Join(" · ", _efforts.Select(AiReasoning.Label)));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string CatalogName { get; private set; }

    [ObservableProperty]
    public partial bool DeclaredImages { get; private set; }

    [ObservableProperty]
    public partial bool DeclaredTools { get; private set; }

    [ObservableProperty]
    public partial bool Included { get; internal set; }

    [ObservableProperty]
    public partial bool CanMoveUp { get; internal set; }

    [ObservableProperty]
    public partial bool CanMoveDown { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string Alias { get; set; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    public partial bool Favorite { get; set; }

    [ObservableProperty]
    public partial bool? Images { get; set; }

    [ObservableProperty]
    public partial bool? Tools { get; set; }

    [ObservableProperty]
    public partial string ContextWindow { get; set; }

    [ObservableProperty]
    public partial string MaxOutputTokens { get; set; }

    internal string[] EffortOptions => ["low", "medium", "high", "xhigh", .. _declaredEfforts.Union(_efforts).Union(_disabledEfforts).Where(e => e is "max" or "ultra" or "persistent")];

    internal bool HasEffort(string level) => _efforts.Contains(level);

    internal void SetEffort(string level, bool enabled)
    {
        if (enabled == _efforts.Contains(level))
        {
            return;
        }
        if (enabled)
        {
            _disabledEfforts.Remove(level);
            _efforts.Add(level);
        }
        else
        {
            _disabledEfforts.Add(level);
            _efforts.Remove(level);
        }
        OnPropertyChanged(nameof(HasReasoning));
        OnPropertyChanged(nameof(ReasoningTip));
    }

    // 目录与手工输入共用表单。刷新仅替换上次由目录填充的值，换服务时撤销旧声明。
    internal void ApplyDirectory(AiModelProfile? model)
    {
        var caps = model?.Capabilities;
        CatalogName = model?.CatalogName ?? string.Empty;
        if (Images is null || DeclaredImages)
        {
            Images = caps?.Images;
            DeclaredImages = caps?.Images.HasValue == true;
        }
        if (Tools is null || DeclaredTools)
        {
            Tools = caps?.Tools;
            DeclaredTools = caps?.Tools.HasValue == true;
        }
        if (_declaredContextWindow || ContextWindow.IsBlank())
        {
            ContextWindow = caps?.ContextWindow?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            _declaredContextWindow = ContextWindow.HasValue();
        }
        if (_declaredMaxOutputTokens || MaxOutputTokens.IsBlank())
        {
            MaxOutputTokens = caps?.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            _declaredMaxOutputTokens = MaxOutputTokens.HasValue();
        }

        var declared = caps?.ReasoningEfforts ?? [];
        if (model is not null && _declaredEfforts.SequenceEqual(declared, StringComparer.Ordinal))
        {
            return;
        }
        _efforts.ExceptWith(_declaredEfforts);
        _declaredEfforts = [.. declared.Except(_efforts, StringComparer.Ordinal)];
        _efforts.UnionWith(_declaredEfforts);
        _efforts.ExceptWith(_disabledEfforts);
        if (model is null)
        {
            // 扩展档位由原网关额外提供，不跨协议复用。
            _disabledEfforts.Clear();
            _efforts.RemoveWhere(level => level is "max" or "ultra" or "persistent");
        }
        OnPropertyChanged(nameof(HasReasoning));
        OnPropertyChanged(nameof(ReasoningTip));
        OnPropertyChanged(nameof(EffortOptions));
    }

    internal AiModelProfile? Build()
    {
        if (!TryReadLimit(ContextWindow, out var context) || !TryReadLimit(MaxOutputTokens, out var output) || output > context)
        {
            return null;
        }
        var caps = new AiModelCapabilities
        {
            Images = Images,
            Tools = Tools,
            DeclaredImages = DeclaredImages,
            DeclaredTools = DeclaredTools,
            DeclaredContextWindow = _declaredContextWindow,
            DeclaredMaxOutputTokens = _declaredMaxOutputTokens,
            DeclaredReasoningEfforts = _declaredEfforts,
            DisabledReasoningEfforts = [.. _disabledEfforts],
            ReasoningEfforts = [.. _efforts],
            ContextWindow = context,
            MaxOutputTokens = output,
        };
        return new AiModelProfile { ModelId = ModelId, Alias = Alias.Trim(), CatalogName = CatalogName, Enabled = Enabled, Favorite = Favorite, Capabilities = caps };
    }

    private static bool TryReadLimit(string text, out int? value)
    {
        value = null;
        if (text.IsBlank())
        {
            return true;
        }
        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit is <= 0 or > 100_000_000)
        {
            return false;
        }
        value = limit;
        return true;
    }

    partial void OnImagesChanged(bool? value) => DeclaredImages = false;
    partial void OnToolsChanged(bool? value) => DeclaredTools = false;
    partial void OnContextWindowChanged(string value) => _declaredContextWindow = false;
    partial void OnMaxOutputTokensChanged(string value) => _declaredMaxOutputTokens = false;
}
