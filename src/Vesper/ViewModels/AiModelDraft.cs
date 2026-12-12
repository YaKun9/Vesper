using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Models;

namespace Vesper.ViewModels;

public enum AiCapabilityState
{
    Unknown,
    Supported,
    Unsupported,
}

public sealed partial class AiModelDraft : ObservableObject
{
    private readonly HashSet<string> _efforts;
    private readonly HashSet<string> _verifiedEfforts;

    internal AiModelDraft(AiModelProfile model)
    {
        ModelId = model.ModelId;
        Alias = model.Alias;
        Favorite = model.Favorite;
        Enabled = model.Enabled;
        var caps = model.Capabilities;
        Images = ToState(caps.Images);
        Tools = ToState(caps.Tools);
        Streaming = ToState(caps.Streaming);
        VerifiedImages = caps.VerifiedImages;
        VerifiedTools = caps.VerifiedTools;
        VerifiedStreaming = caps.VerifiedStreaming;
        ContextWindow = caps.ContextWindow?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        MaxOutputTokens = caps.MaxOutputTokens?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        _efforts = new HashSet<string>(caps.ReasoningEfforts, StringComparer.Ordinal);
        _verifiedEfforts = new HashSet<string>(caps.VerifiedReasoningEfforts, StringComparer.Ordinal);
    }

    public string ModelId { get; }
    public string DisplayName => Alias.OrDefault(ModelId);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string Alias { get; set; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    public partial bool Favorite { get; set; }

    [ObservableProperty]
    public partial AiCapabilityState Images { get; set; }

    [ObservableProperty]
    public partial AiCapabilityState Tools { get; set; }

    [ObservableProperty]
    public partial AiCapabilityState Streaming { get; set; }

    [ObservableProperty]
    public partial bool VerifiedImages { get; private set; }

    [ObservableProperty]
    public partial bool VerifiedTools { get; private set; }

    [ObservableProperty]
    public partial bool VerifiedStreaming { get; private set; }

    [ObservableProperty]
    public partial string ContextWindow { get; set; }

    [ObservableProperty]
    public partial string MaxOutputTokens { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedEffortEnabled), nameof(VerifiedEffort))]
    public partial string SelectedEffort { get; set; } = "low";

    public bool SelectedEffortEnabled
    {
        get => _efforts.Contains(SelectedEffort);
        set
        {
            if (value)
            {
                _efforts.Add(SelectedEffort);
            }
            else
            {
                _efforts.Remove(SelectedEffort);
                _verifiedEfforts.Remove(SelectedEffort);
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(VerifiedEffort));
        }
    }

    public bool VerifiedEffort => _verifiedEfforts.Contains(SelectedEffort);

    internal void ClearVerification()
    {
        // 换服务身份后，旧服务实测的结果不能继续充当新服务的能力声明。
        if (VerifiedImages)
        {
            Images = AiCapabilityState.Unknown;
        }
        if (VerifiedTools)
        {
            Tools = AiCapabilityState.Unknown;
        }
        if (VerifiedStreaming)
        {
            Streaming = AiCapabilityState.Unknown;
        }
        _efforts.ExceptWith(_verifiedEfforts);
        _verifiedEfforts.Clear();
        OnPropertyChanged(nameof(SelectedEffortEnabled));
        OnPropertyChanged(nameof(VerifiedEffort));
    }

    internal void MarkVerified(string capability)
    {
        Streaming = AiCapabilityState.Supported;
        VerifiedStreaming = true;
        switch (capability)
        {
            case nameof(Images):
                Images = AiCapabilityState.Supported;
                VerifiedImages = true;
                break;
            case nameof(Tools):
                Tools = AiCapabilityState.Supported;
                VerifiedTools = true;
                break;
            case nameof(SelectedEffort):
                SelectedEffortEnabled = true;
                _verifiedEfforts.Add(SelectedEffort);
                OnPropertyChanged(nameof(VerifiedEffort));
                break;
        }
    }

    internal AiModelProfile? Build()
    {
        if (!TryReadLimit(ContextWindow, out var context) || !TryReadLimit(MaxOutputTokens, out var output) || output > context)
        {
            return null;
        }
        var caps = new AiModelCapabilities
        {
            Images = ToFlag(Images),
            Tools = ToFlag(Tools),
            Streaming = ToFlag(Streaming),
            VerifiedImages = VerifiedImages,
            VerifiedTools = VerifiedTools,
            VerifiedStreaming = VerifiedStreaming,
            ReasoningEfforts = [.. _efforts],
            VerifiedReasoningEfforts = [.. _verifiedEfforts],
            ContextWindow = context,
            MaxOutputTokens = output,
        };
        return new AiModelProfile { ModelId = ModelId, Alias = Alias.Trim(), Enabled = Enabled, Favorite = Favorite, Capabilities = caps };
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

    private static AiCapabilityState ToState(bool? value)
    {
        return value switch
        {
            true => AiCapabilityState.Supported,
            false => AiCapabilityState.Unsupported,
            null => AiCapabilityState.Unknown,
        };
    }

    private static bool? ToFlag(AiCapabilityState state)
    {
        return state switch
        {
            AiCapabilityState.Supported => true,
            AiCapabilityState.Unsupported => false,
            _ => null,
        };
    }

    partial void OnImagesChanged(AiCapabilityState value) => VerifiedImages = false;
    partial void OnToolsChanged(AiCapabilityState value) => VerifiedTools = false;
    partial void OnStreamingChanged(AiCapabilityState value) => VerifiedStreaming = false;
}
