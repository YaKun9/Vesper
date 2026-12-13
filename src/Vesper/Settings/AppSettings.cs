using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Media;
using TKCode.Arc;
using TKCode.Arc.Localization;
using TKCode.Terminal.Avalonia;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Utilities;

namespace Vesper.Settings;

/// <summary>
/// 应用非敏感偏好配置（持久化至 <c>%AppData%/Vesper/settings.json</c>）。
/// 敏感凭据（SSH 密码与 AI API Key）标记为 <see cref="JsonIgnoreAttribute"/>，由 <see cref="CredentialVault"/> 独立加密落盘。
/// </summary>
public sealed class AppSettings
{
    internal const int MinimumTerminalFontSize = 11;
    internal const int MaximumTerminalFontSize = 20;

    private ISettingsStore _store = null!;
    private PreferenceWriter? _preferences;

    public event Action? TerminalAppearanceChanged;
    internal event Action? TerminalColorsChanged;

    public static AppSettings Current => field ??= Load(Store);

    public static string DefaultPath { get; } = AppPaths.SettingsFile;

    public static ISettingsStore Store { get; set; } = new FileSettingsStore(DefaultPath);

    [JsonInclude]
    public Guid? CredentialRevision { get; internal set; }

    public ArcAppearance Appearance { get; set; } = ArcAppearance.System;
    public string Language { get; set; } = LanguageTags.ZhCN.Value;
    public string UiFontFamily
    {
        get;
        set
        {
            var name = value.Trim();
            // 配置只存一个本机字体名，不能把它解释为 Avalonia 资源地址或字体列表。
            if (name.Any(char.IsControl) || name.Contains('#') || name.Contains(',') || name.EqualsIgnoreCase(FontFamily.DefaultFontFamilyName))
            {
                throw new ArgumentException("Invalid interface font family.", nameof(value));
            }
            field = name.EqualsIgnoreCase("Inter") ? string.Empty : name;
        }
    } = string.Empty;

    public int UiFontSize
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, InterfaceTypography.MinimumSize);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, InterfaceTypography.MaximumSize);
            field = value;
        }
    } = 14;

    public string? DockLayout { get; set; }
    public bool AiWorkspaceActive { get; set; }
    public bool AiConversationListHidden { get; set; }
    public WindowPlacement? Window { get; set; }

    public int SshKeepAliveSeconds
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 600);
            field = value;
        }
    } = 30;

    public double TerminalFontSize
    {
        get;
        set
        {
            if (double.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            var size = Math.Clamp(Math.Round(value), MinimumTerminalFontSize, MaximumTerminalFontSize);
            if (size != field)
            {
                field = size;
                TerminalAppearanceChanged?.Invoke();
            }
        }
    } = 13;

    public string TerminalFontFamily
    {
        get;
        set
        {
            var family = value.Trim();
            if (!family.EqualsOrdinal(field))
            {
                field = family;
                TerminalAppearanceChanged?.Invoke();
            }
        }
    } = string.Empty;

    public string TerminalColorScheme
    {
        get;
        set
        {
            var scheme = TerminalColorSchemes.Contains(value) ? value : TerminalColorSchemes.FollowApp;
            if (scheme != field)
            {
                field = scheme;
                NotifyTerminalColorsChanged();
            }
        }
    } = TerminalColorSchemes.FollowApp;

    public double TerminalLineHeight
    {
        get;
        set
        {
            if (double.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            var height = Math.Clamp(value, 1.0, 1.8);
            if (height != field)
            {
                field = height;
                TerminalAppearanceChanged?.Invoke();
            }
        }
    } = 1.0;

    public TerminalCursorBlink TerminalCursorBlink
    {
        get;
        set
        {
            var blink = Enum.IsDefined(value) ? value : TerminalCursorBlink.Program;
            if (blink != field)
            {
                field = blink;
                TerminalAppearanceChanged?.Invoke();
            }
        }
    } = TerminalCursorBlink.Program;

    public double TerminalMinimumContrastRatio
    {
        get;
        set
        {
            if (double.IsNaN(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            var ratio = Math.Clamp(value, 1.0, 21.0);
            if (ratio != field)
            {
                field = ratio;
                TerminalAppearanceChanged?.Invoke();
            }
        }
    } = 1.0;

    // 回滚容量仅在创建终端核心时读取，调整它不改变已打开的字符网格。
    public int TerminalScrollbackLines
    {
        get;
        set => field = Math.Clamp(value, 500, 100_000);
    } = 5000;

    public List<HostProfile> Hosts { get; set; } =
    [
        new HostProfile { Name = "localhost", Host = "127.0.0.1", Port = 22, Username = "root", Tag = "Local" },
    ];

    [JsonInclude]
    public int ConfigurationVersion { get; internal set; }

    [JsonPropertyName("AiCatalog")]
    public AiCatalog Ai { get; set; } = new();

    public CommandPreferences CommandPreferences { get; set; } = new();

    private PreferenceWriter Preferences => _preferences ??= new PreferenceWriter(this, _store);

    public static AppSettings Load(ISettingsStore store)
    {
        var json = store.Read();
        if (json is null)
        {
            return new AppSettings { _store = store, ConfigurationVersion = 2 };
        }
        var settings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings) ?? throw new JsonException(AppLangResources.Get(AppLangResourceKind.EmptySettingsFile));
        settings._store = store;
        switch (settings.ConfigurationVersion)
        {
            case 0:
                // 在 PreferenceWriter 创建之前完成升级。失败时保留原修订，不能用新版偏好覆盖旧密钥。
                settings.UpgradeConfiguration(json);
                break;
            case 2:
                settings.Ai.Validate();
                store.PopulateSecrets(settings, null);
                break;
            default:
                throw new JsonException("Unsupported configuration version.");
        }
        return settings;
    }

    public FontFamily ResolveTerminalFontFamily()
    {
        if (TerminalFontFamily.Length == 0)
        {
            return TerminalFonts.DefaultFamily;
        }

        return TerminalFonts.Resolve(TerminalFontFamily, FontManager.Current.SystemFonts);
    }

    /// <summary>
    /// 显式保存配置与加密凭据（用于「保存主机」「保存 AI 配置」）。若磁盘写入失败则直接抛出异常由调用方提示用户。
    /// </summary>
    public void Save()
    {
        if (Design.IsDesignMode)
        {
            return;
        }

        Preferences.Commit(includeCredentials: true);
    }

    /// <summary>
    /// 合并突发的窗口、布局和外观变化。显式保存和退出时处理最后一次变更。
    /// </summary>
    public void TrySavePreferences()
    {
        if (!Design.IsDesignMode)
        {
            Preferences.Schedule();
        }
    }

    public void TrackTheme()
    {
        ArcTheme.Manager.StateChanged += (_, e) =>
        {
            if (e.NewState.Appearance != Appearance)
            {
                Appearance = e.NewState.Appearance;
                TrySavePreferences();
            }

            if (TerminalColorScheme == TerminalColorSchemes.FollowApp && e.WasDark != e.IsDark)
            {
                NotifyTerminalColorsChanged();
            }
        };
    }

    public void TrackWindow(Window window)
    {
        Window?.Restore(window);
        window.Closing += (_, _) =>
        {
            Window = WindowPlacement.Capture(window, Window);
            TrySavePreferences();
        };
    }

    internal TerminalColors ResolveTerminalColors() => TerminalColorSchemes.Resolve(TerminalColorScheme, ArcTheme.Manager.IsDark);

    internal void SaveCatalog(AiCatalog next)
    {
        next.Validate();
        var includeCredentials = !Ai.Services.Select(s => (s.ServiceId, s.Revision)).SequenceEqual(next.Services.Select(s => (s.ServiceId, s.Revision)));
        // 不把尚未写入的目录暴露给正在续接的对话或后台偏好快照。
        var candidate = (AppSettings)MemberwiseClone();
        candidate.Ai = next;
        Preferences.Commit(includeCredentials, candidate);
        CredentialRevision = candidate.CredentialRevision;
        Ai = next;
    }

    internal void SavePreferences() => Preferences.Commit(includeCredentials: false);

    internal Task FlushPreferencesAsync() => _preferences?.FlushAsync() ?? Task.CompletedTask;

    internal string ToJson() => JsonSerializer.Serialize(this, AppSettingsJsonContext.Default.AppSettings);

    private void UpgradeConfiguration(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("AiCatalog", out _) || root.TryGetProperty(nameof(ConfigurationVersion), out _))
        {
            throw new JsonException("Invalid configuration version.");
        }
        var old = root.TryGetProperty(nameof(Ai), out var ai) ? ai.Deserialize(AppSettingsJsonContext.Default.LegacyAiSettings) ?? throw new JsonException() : new LegacyAiSettings();
        var legacy = new AiSettings { Protocol = old.Protocol, Endpoint = old.Endpoint, Model = old.Model };
        _store.PopulateSecrets(this, legacy);

        // 原版未打开过 AI 的用户也会写入默认地址与示例模型。不能据此制造一项服务。
        var sample = old.Endpoint == "https://api.openai.com/v1" && old.Model == "gpt-4o-mini";
        if (legacy.ApiKey.HasValue() || old.Protocol != AiProtocol.ChatCompletions || (!sample && (old.Endpoint.HasValue() || old.Model.HasValue())))
        {
            Ai = AiCatalog.FromSettings(legacy);
        }
        Ai.Validate();
        ConfigurationVersion = 2;
        if (CredentialRevision.HasValue || Ai.Services.Count != 0)
        {
            _store.SaveConfiguration(this);
        }
        else
        {
            _store.Write(ToJson());
        }
    }

    private void NotifyTerminalColorsChanged()
    {
        TerminalColorsChanged?.Invoke();
        TerminalAppearanceChanged?.Invoke();
    }
}

public sealed class WindowPlacement
{
    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool IsMaximized { get; set; }

    public static WindowPlacement Capture(Window window, WindowPlacement? previous)
    {
        var maximized = window.WindowState == WindowState.Maximized;
        if (maximized && previous is not null)
        {
            return new WindowPlacement
            {
                X = previous.X,
                Y = previous.Y,
                Width = previous.Width,
                Height = previous.Height,
                IsMaximized = true,
            };
        }
        return new WindowPlacement
        {
            X = window.Position.X,
            Y = window.Position.Y,
            Width = window.ClientSize.Width,
            Height = window.ClientSize.Height,
            IsMaximized = maximized,
        };
    }

    public void Restore(Window window)
    {
        if (Width >= window.MinWidth && Height >= window.MinHeight)
        {
            window.Width = Width;
            window.Height = Height;
        }
        var position = new Avalonia.PixelPoint(X, Y);
        foreach (var screen in window.Screens.All)
        {
            if (screen.WorkingArea.Contains(position))
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Position = position;
                break;
            }
        }
        if (IsMaximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }
}

internal sealed class LegacyAiSettings
{
    public AiProtocol Protocol { get; init; }
    public string Endpoint { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(LegacyAiSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext { }
