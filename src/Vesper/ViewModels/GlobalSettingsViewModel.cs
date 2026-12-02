using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TKCode.Terminal.Avalonia;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public enum SettingsSection
{
    Appearance,
    Terminal,
    Ai,
    Workspace,
}

public sealed record TerminalFontOption(string Family);

public sealed partial class GlobalSettingsViewModel : ObservableObject
{
    private readonly TerminalFontOption _defaultFontOption = new(string.Empty);
    private readonly SessionManager _sessionManager;
    private readonly OpsAgentService _agent;
    private readonly AppSettings _settings = AppSettings.Current;

    private AppLangResourceKind? _saveStatusKind;

    internal GlobalSettingsViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        _sessionManager = sessionManager;
        _agent = agent;

        TerminalFontOptions =
        [
            _defaultFontOption,
            .. TerminalFonts.GetInstalledFontNames(FontManager.Current.SystemFonts).Select(name => new TerminalFontOption(name)),
        ];
        var selectedFont = TerminalFontOptions.FirstOrDefault(option => option.Family.EqualsIgnoreCase(_settings.TerminalFontFamily));
        SelectedTerminalFont = selectedFont ?? _defaultFontOption;

        var ai = _settings.Ai;
        AiEndpoint = ai.Endpoint;
        AiModel = ai.Model;
        AiApiKey = ai.ApiKey;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsAppearance))]
    [NotifyPropertyChangedFor(nameof(ShowsTerminal))]
    [NotifyPropertyChangedFor(nameof(ShowsAi))]
    [NotifyPropertyChangedFor(nameof(ShowsWorkspace))]
    public partial SettingsSection SelectedSection { get; set; } = SettingsSection.Appearance;

    public bool ShowsAppearance => SelectedSection == SettingsSection.Appearance;
    public bool ShowsTerminal => SelectedSection == SettingsSection.Terminal;

    [ObservableProperty]
    public partial IReadOnlyList<KnownHostEntry> KnownHosts { get; private set; } = [];

    [ObservableProperty]
    public partial string? SshError { get; private set; }

    public int KeepAliveSeconds
    {
        get => _settings.SshKeepAliveSeconds;
        set
        {
            if (_settings.SshKeepAliveSeconds == value)
            {
                return;
            }
            var previous = _settings.SshKeepAliveSeconds;
            _settings.SshKeepAliveSeconds = value;
            try
            {
                _settings.SavePreferences();
                SshError = null;
            }
            catch (Exception ex)
            {
                _settings.SshKeepAliveSeconds = previous;
                SshError = ex.Message;
            }
            OnPropertyChanged();
        }
    }

    public bool ShowsAi => SelectedSection == SettingsSection.Ai;
    public bool ShowsWorkspace => SelectedSection == SettingsSection.Workspace;

    public IReadOnlyList<TerminalFontOption> TerminalFontOptions { get; }

    public Func<object?, string?> TerminalFontTextSelector
    {
        get
        {
            var defaultLabel = AppLangResources.Get(AppLangResourceKind.DefaultTerminalFont);
            var defaultOption = _defaultFontOption;
            return item =>
            {
                return item switch
                {
                    TerminalFontOption option when ReferenceEquals(option, defaultOption) => defaultLabel,
                    TerminalFontOption option => option.Family,
                    _ => null,
                };
            };
        }
    }

    [ObservableProperty]
    public partial TerminalFontOption? SelectedTerminalFont { get; set; }

    public IReadOnlyList<string> TerminalColorSchemeOptions => TerminalColorSchemes.Options;

    public Func<object?, string?> TerminalColorSchemeTextSelector
    {
        get
        {
            var followApp = AppLangResources.Get(AppLangResourceKind.FollowAppTheme);
            return item =>
            {
                return item switch
                {
                    TerminalColorSchemes.FollowApp => followApp,
                    string id => TerminalColorSchemes.GetPresetLabel(id),
                    _ => null,
                };
            };
        }
    }

    public Func<object?, string?> TerminalContrastTextSelector
    {
        get
        {
            var off = AppLangResources.Get(AppLangResourceKind.ContrastOff);
            var standard = AppLangResources.Get(AppLangResourceKind.ContrastStandard);
            var high = AppLangResources.Get(AppLangResourceKind.ContrastHigh);
            return item =>
            {
                return item switch
                {
                    1.0 => off,
                    4.5 => standard,
                    7.0 => high,
                    double ratio => ratio.ToString(CultureInfo.CurrentCulture),
                    _ => null,
                };
            };
        }
    }

    public string TerminalColorScheme
    {
        get => _settings.TerminalColorScheme;
        set
        {
            var previous = _settings.TerminalColorScheme;
            _settings.TerminalColorScheme = value;
            if (_settings.TerminalColorScheme != previous)
            {
                _settings.TrySavePreferences();
                OnPropertyChanged();
            }
        }
    }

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

    public double TerminalLineHeight
    {
        get => _settings.TerminalLineHeight;
        set
        {
            var previous = _settings.TerminalLineHeight;
            _settings.TerminalLineHeight = value;
            if (_settings.TerminalLineHeight != previous)
            {
                _settings.TrySavePreferences();
                OnPropertyChanged();
            }
        }
    }

    public TerminalCursorBlink TerminalCursorBlink
    {
        get => _settings.TerminalCursorBlink;
        set
        {
            var previous = _settings.TerminalCursorBlink;
            _settings.TerminalCursorBlink = value;
            if (_settings.TerminalCursorBlink != previous)
            {
                _settings.TrySavePreferences();
                OnPropertyChanged();
            }
        }
    }

    public double TerminalMinimumContrastRatio
    {
        get => _settings.TerminalMinimumContrastRatio;
        set
        {
            var previous = _settings.TerminalMinimumContrastRatio;
            _settings.TerminalMinimumContrastRatio = value;
            if (_settings.TerminalMinimumContrastRatio != previous)
            {
                _settings.TrySavePreferences();
                OnPropertyChanged();
            }
        }
    }

    public int TerminalScrollbackLines
    {
        get => _settings.TerminalScrollbackLines;
        set
        {
            var previous = _settings.TerminalScrollbackLines;
            _settings.TerminalScrollbackLines = value;
            if (_settings.TerminalScrollbackLines != previous)
            {
                _settings.TrySavePreferences();
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty]
    public partial string AiEndpoint { get; set; }

    [ObservableProperty]
    public partial string AiModel { get; set; }

    [ObservableProperty]
    public partial string AiApiKey { get; set; }

    public string SaveStatus => _saveStatusKind is { } kind ? AppLangResources.Get(kind) : string.Empty;

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(TerminalFontTextSelector));
        OnPropertyChanged(nameof(TerminalColorSchemeTextSelector));
        OnPropertyChanged(nameof(TerminalContrastTextSelector));
        OnPropertyChanged(nameof(SaveStatus));
    }

    internal async Task RevokeHostAsync(KnownHostEntry entry)
    {
        try
        {
            await Task.Run(() => KnownHostsStore.Current.Revoke(entry));
            RefreshKnownHosts();
        }
        catch (Exception ex)
        {
            SshError = ex is System.Text.Json.JsonException ? AppLangResources.Get(AppLangResourceKind.InvalidKnownHosts) : ex.Message;
        }
    }

    private void RefreshKnownHosts()
    {
        try
        {
            KnownHosts = KnownHostsStore.Current.Trusted();
            SshError = null;
        }
        catch (Exception ex)
        {
            SshError = ex is System.Text.Json.JsonException ? AppLangResources.Get(AppLangResourceKind.InvalidKnownHosts) : ex.Message;
        }
    }

    partial void OnSelectedSectionChanged(SettingsSection value)
    {
        if (value == SettingsSection.Terminal)
        {
            RefreshKnownHosts();
        }
    }

    partial void OnSelectedTerminalFontChanged(TerminalFontOption? value)
    {
        if (value is null)
        {
            return;
        }
        var previous = _settings.TerminalFontFamily;
        _settings.TerminalFontFamily = value.Family;
        if (!_settings.TerminalFontFamily.EqualsOrdinal(previous))
        {
            _settings.TrySavePreferences();
        }
    }

    [RelayCommand]
    private void SelectSection(SettingsSection section) => SelectedSection = section;

    [RelayCommand]
    private void SaveAiSettings()
    {
        var previous = _settings.Ai;
        _settings.Ai = new AiSettings { Endpoint = AiEndpoint.Trim(), Model = AiModel.Trim(), ApiKey = AiApiKey.Trim() };

        try
        {
            _settings.Save();
        }
        catch (Exception ex)
        {
            _settings.Ai = previous;
            _sessionManager.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceSettings), AppLangResources.Format(AppLangResourceKind.SaveAiFailedLog, ex.Message), LogLevel.Error);
            SetSaveStatus(AppLangResourceKind.SaveAiFailed);
            return;
        }

        _sessionManager.AppendLog("AI", AppLangResources.Format(AppLangResourceKind.AiSettingsSavedLog, AiModel, AiEndpoint), LogLevel.Success);
        _agent.ResetAllSessions();
        SetSaveStatus(AppLangResourceKind.AiSettingsApplied);
    }

    private void SetSaveStatus(AppLangResourceKind kind)
    {
        _saveStatusKind = kind;
        OnPropertyChanged(nameof(SaveStatus));
    }
}
