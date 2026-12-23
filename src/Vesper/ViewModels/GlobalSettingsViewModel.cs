using System.Globalization;
using System.Reflection;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TKCode.Arc;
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
    About,
}

public sealed record TerminalFontOption(string Family);
public sealed record InterfaceFontOption(string Family, bool IsAvailable = true);

public sealed partial class GlobalSettingsViewModel : ObservableObject
{
    private readonly TerminalFontOption _defaultFontOption = new(string.Empty);
    private readonly AppSettings _settings = AppSettings.Current;

    internal GlobalSettingsViewModel(MainViewModel main, SessionManager sessionManager)
    {
        Catalog = new AiCatalogEditor(main, sessionManager);

        List<TerminalFontOption> terminalOptions =
        [
            _defaultFontOption,
            .. TerminalFonts.GetInstalledFontNames(FontManager.Current.SystemFonts).Select(name => new TerminalFontOption(name)),
        ];
        var families = terminalOptions.Select(option => option.Family)
            .Where(name => name.Length > 0 && !name.Contains(',') && !name.EqualsIgnoreCase("Inter") && !name.EqualsIgnoreCase("Geist"))
            .Order(StringComparer.CurrentCultureIgnoreCase);
        var options = new List<InterfaceFontOption> { new(string.Empty), new("Geist") };
        // Avalonia 12.2.1 也会把字形查找失败的名字加入 SystemFonts。仅向平台核实当前系统字体。
        var preference = _settings.UiFontFamily;
        options.AddRange(families.Select(name => new InterfaceFontOption(name, !name.EqualsIgnoreCase(preference) || FontManager.Current.SystemFonts.TryGetFamilyTypefaces(name, out _))));
        var selected = options.FirstOrDefault(option => option.Family.EqualsIgnoreCase(preference));
        if (selected is null)
        {
            // 系统字体可能随设备迁移或被卸载，保留原偏好，直到用户重新选择。
            selected = new InterfaceFontOption(preference, false);
            options.Add(selected);
        }
        InterfaceFontOptions = options;
        SelectedInterfaceFont = selected;

        var selectedFont = terminalOptions.FirstOrDefault(option => option.Family.EqualsIgnoreCase(_settings.TerminalFontFamily));
        if (selectedFont is null)
        {
            // 组合字体链和暂时未安装的字体不在系统列表中，打开设置时仍应回显原值。
            selectedFont = new TerminalFontOption(_settings.TerminalFontFamily);
            terminalOptions.Add(selectedFont);
        }
        TerminalFontOptions = terminalOptions;
        SelectedTerminalFont = selectedFont;
    }

    public static string AppVersion { get; } = typeof(GlobalSettingsViewModel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsAppearance))]
    [NotifyPropertyChangedFor(nameof(ShowsTerminal))]
    [NotifyPropertyChangedFor(nameof(ShowsAi))]
    [NotifyPropertyChangedFor(nameof(ShowsWorkspace))]
    [NotifyPropertyChangedFor(nameof(ShowsAbout))]
    public partial SettingsSection SelectedSection { get; set; } = SettingsSection.Appearance;

    public bool ShowsAppearance => SelectedSection == SettingsSection.Appearance;
    public bool ShowsTerminal => SelectedSection == SettingsSection.Terminal;

    [ObservableProperty]
    public partial bool ShowsCommands { get; private set; }

    [ObservableProperty]
    public partial CommandSettingsEditor? Commands { get; private set; }

    [ObservableProperty]
    public partial bool ShowsKnownHosts { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KnownHostsCountLabel))]
    public partial IReadOnlyList<KnownHostEntry> KnownHosts { get; private set; } = [];

    public string KnownHostsCountLabel => AppLangResources.Format(AppLangResourceKind.KnownHostsCount, KnownHosts.Count);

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
    public bool ShowsAbout => SelectedSection == SettingsSection.About;

    public IReadOnlyList<InterfaceFontOption> InterfaceFontOptions { get; }
    public IReadOnlyList<int> InterfaceFontSizes { get; } = [.. Enumerable.Range(InterfaceTypography.MinimumSize, InterfaceTypography.MaximumSize - InterfaceTypography.MinimumSize + 1)];

    public Func<object?, string?> InterfaceFontTextSelector => GetInterfaceFontText;

    [ObservableProperty]
    public partial InterfaceFontOption? SelectedInterfaceFont { get; set; }

    public int InterfaceFontSize
    {
        get => _settings.UiFontSize;
        set
        {
            if (_settings.UiFontSize != value)
            {
                _settings.UiFontSize = value;
                ApplyInterfaceTypography();
                OnPropertyChanged();
            }
        }
    }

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

    public AiCatalogEditor Catalog { get; }
    public AiSettingsEditor Ai => Catalog.Service;

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(KnownHostsCountLabel));
        OnPropertyChanged(nameof(InterfaceFontTextSelector));
        OnPropertyChanged(nameof(TerminalFontTextSelector));
        OnPropertyChanged(nameof(TerminalColorSchemeTextSelector));
        OnPropertyChanged(nameof(TerminalContrastTextSelector));
        Catalog.Refresh();
        Commands?.RefreshLanguage();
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

    private static string? GetInterfaceFontText(object? item)
    {
        return item switch
        {
            InterfaceFontOption { Family.Length: 0 } => AppLangResources.Get(AppLangResourceKind.DefaultInterfaceFont),
            InterfaceFontOption { IsAvailable: false } option => AppLangResources.Format(AppLangResourceKind.UnavailableInterfaceFont, option.Family),
            InterfaceFontOption option => option.Family,
            _ => null,
        };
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

    partial void OnSelectedInterfaceFontChanged(InterfaceFontOption? value)
    {
        if (value is not null && !value.Family.EqualsIgnoreCase(_settings.UiFontFamily))
        {
            _settings.UiFontFamily = value.Family;
            ApplyInterfaceTypography();
        }
    }

    private void ApplyInterfaceTypography()
    {
        ArcTheme.Apply(theme => InterfaceTypography.Configure(theme, _settings));
        _settings.TrySavePreferences();
    }

    partial void OnSelectedTerminalFontChanged(TerminalFontOption? value)
    {
        if (value is not null && !value.Family.EqualsIgnoreCase(_settings.TerminalFontFamily))
        {
            _settings.TerminalFontFamily = value.Family;
            _settings.TrySavePreferences();
        }
    }

    [RelayCommand]
    private void SelectSection(SettingsSection section)
    {
        Catalog.Close();
        ShowsKnownHosts = false;
        ShowsCommands = false;
        SelectedSection = section;
    }

    [RelayCommand]
    private void OpenCommands()
    {
        Commands ??= new CommandSettingsEditor(AgentSlashCommands.Registry);
        ShowsCommands = true;
    }

    [RelayCommand]
    private void OpenKnownHosts()
    {
        RefreshKnownHosts();
        ShowsKnownHosts = true;
    }

    [RelayCommand]
    private void OpenService(AiServiceProfile? service)
    {
        Catalog.Open(service);
        OnPropertyChanged(nameof(Ai));
    }
}
