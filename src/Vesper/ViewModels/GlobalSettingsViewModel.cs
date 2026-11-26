using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public enum SettingsSection
{
    Appearance,
    Ai,
    Workspace
}

public sealed record TerminalFontOption(string Family, string ResolvedFamily);

public sealed partial class GlobalSettingsViewModel : ObservableObject
{
    private readonly TerminalFontOption _defaultFontOption = new(string.Empty, string.Empty);
    private readonly SessionManager _sessionManager;
    private readonly OpsAgentService _agent;
    private readonly AppSettings _settings = AppSettings.Current;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsAppearance))]
    [NotifyPropertyChangedFor(nameof(ShowsAi))]
    [NotifyPropertyChangedFor(nameof(ShowsWorkspace))]
    private SettingsSection _selectedSection = SettingsSection.Appearance;

    public bool ShowsAppearance => SelectedSection == SettingsSection.Appearance;
    public bool ShowsAi => SelectedSection == SettingsSection.Ai;
    public bool ShowsWorkspace => SelectedSection == SettingsSection.Workspace;

    public IReadOnlyList<TerminalFontOption> TerminalFontOptions { get; }

    public Func<object?, string?> TerminalFontTextSelector
    {
        get
        {
            var defaultLabel = AppLangResources.Get(AppLangResourceKind.DefaultTerminalFont);
            var defaultOption = _defaultFontOption;
            return item => item is TerminalFontOption option
                ? (ReferenceEquals(option, defaultOption) ? defaultLabel : option.Family)
                : null;
        }
    }

    [ObservableProperty]
    private TerminalFontOption? _selectedTerminalFont;

    public FontFamily TerminalPreviewFont => _settings.ResolveTerminalFontFamily();

    public double TerminalFontSize
    {
        get => _settings.TerminalFontSize;
        set
        {
            var previous = _settings.TerminalFontSize;
            _settings.TerminalFontSize = value;
            if (_settings.TerminalFontSize != previous)
            {
                _settings.TrySavePreferences();
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty]
    private string _aiEndpoint;

    [ObservableProperty]
    private string _aiModel;

    [ObservableProperty]
    private string _aiApiKey;

    private AppLangResourceKind? _saveStatusKind;

    public string SaveStatus => _saveStatusKind is { } kind ? AppLangResources.Get(kind) : string.Empty;

    internal GlobalSettingsViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        _sessionManager = sessionManager;
        _agent = agent;

        TerminalFontOptions =
        [
            _defaultFontOption,
            ..TerminalFonts.GetInstalledFonts(FontManager.Current.SystemFonts)
                .Select(font => new TerminalFontOption(font.Name, font.ResolvedName))
        ];

        var selected = TerminalFontOptions.FirstOrDefault(option =>
            string.Equals(option.Family, _settings.TerminalFontFamily, StringComparison.OrdinalIgnoreCase));
        if (selected is null)
        {
            var effectiveFont = TerminalPreviewFont;
            if (!ReferenceEquals(effectiveFont, TerminalFonts.DefaultFamily))
            {
                selected = TerminalFontOptions.FirstOrDefault(option =>
                    string.Equals(option.ResolvedFamily, effectiveFont.Name, StringComparison.OrdinalIgnoreCase));
            }
        }
        _selectedTerminalFont = selected ?? _defaultFontOption;

        var ai = _settings.Ai;
        _aiEndpoint = ai.Endpoint;
        _aiModel = ai.Model;
        _aiApiKey = ai.ApiKey;
    }

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(TerminalFontTextSelector));
        OnPropertyChanged(nameof(SaveStatus));
    }

    partial void OnSelectedTerminalFontChanged(TerminalFontOption? value)
    {
        if (value is null)
        {
            return;
        }
        var previous = _settings.TerminalFontFamily;
        _settings.TerminalFontFamily = value.Family;
        if (!string.Equals(_settings.TerminalFontFamily, previous, StringComparison.Ordinal))
        {
            _settings.TrySavePreferences();
            OnPropertyChanged(nameof(TerminalPreviewFont));
        }
    }

    [RelayCommand]
    private void SelectSection(SettingsSection section) => SelectedSection = section;

    [RelayCommand]
    private void SaveAiSettings()
    {
        var previous = _settings.Ai;
        _settings.Ai = new AiSettings
        {
            Endpoint = AiEndpoint.Trim(),
            Model = AiModel.Trim(),
            ApiKey = AiApiKey.Trim()
        };

        try
        {
            _settings.Save();
        }
        catch (Exception ex)
        {
            _settings.Ai = previous;
            _sessionManager.AppendLog(
                AppLangResources.Get(AppLangResourceKind.LogSourceSettings),
                AppLangResources.Format(AppLangResourceKind.SaveAiFailedLog, ex.Message),
                LogLevel.Error);
            SetSaveStatus(AppLangResourceKind.SaveAiFailed);
            return;
        }

        _sessionManager.AppendLog(
            "AI",
            AppLangResources.Format(AppLangResourceKind.AiSettingsSavedLog, AiModel, AiEndpoint),
            LogLevel.Success);
        _agent.ResetAllSessions();
        SetSaveStatus(AppLangResourceKind.AiSettingsApplied);
    }

    private void SetSaveStatus(AppLangResourceKind kind)
    {
        _saveStatusKind = kind;
        OnPropertyChanged(nameof(SaveStatus));
    }
}
