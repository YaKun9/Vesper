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

    public int TerminalScrollbackLines
    {
        get;
        set
        {
            var lines = Math.Clamp(value, 500, 100_000);
            if (lines != field)
            {
                field = lines;
                TerminalAppearanceChanged?.Invoke();
            }
        }
    } = 5000;

    public List<HostProfile> Hosts { get; set; } =
    [
        new HostProfile { Name = "localhost", Host = "127.0.0.1", Port = 22, Username = "root", Tag = "Local" },
    ];

    public AiSettings Ai { get; set; } = new();

    public static AppSettings Load(ISettingsStore store)
    {
        var json = store.Read();
        AppSettings settings;
        if (json is null)
        {
            settings = new AppSettings();
        }
        else
        {
            settings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings) ?? throw new JsonException(AppLangResources.Get(AppLangResourceKind.EmptySettingsFile));
        }

        settings._store = store;
        if (json is not null)
        {
            store.PopulateSecrets(settings);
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

        _store.SaveConfiguration(this);
    }

    /// <summary>
    /// 后台静默保存非敏感界面偏好（窗口位置、Dock 布局、主题切换）；IO 失败时安全忽略。
    /// </summary>
    public void TrySavePreferences()
    {
        if (Design.IsDesignMode)
        {
            return;
        }

        try
        {
            SavePreferences();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 窗口布局或主题外观属于体验偏好，磁盘只读或被占用时忽略保存不影响运行状态。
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

    internal void SavePreferences() => _store.Write(ToJson());

    internal string ToJson() => JsonSerializer.Serialize(this, AppSettingsJsonContext.Default.AppSettings);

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

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext { }
