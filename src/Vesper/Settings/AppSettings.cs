using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Media;
using TKCode.Arc;
using TKCode.Arc.Localization;
using TKCode.Terminal.Avalonia;
using Vesper.Localization;
using Vesper.Models;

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

    public static AppSettings Current => field ??= Load(Store);

    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "Vesper",
        "settings.json");

    public static ISettingsStore Store { get; set; } = new FileSettingsStore(DefaultPath);

    [JsonInclude]
    public Guid? CredentialRevision { get; internal set; }

    public ArcAppearance Appearance { get; set; } = ArcAppearance.System;
    public string Language { get; set; } = LanguageTags.ZhCN.Value;
    public string? DockLayout { get; set; }
    public WindowPlacement? Window { get; set; }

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
            if (!string.Equals(family, field, StringComparison.Ordinal))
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

    public event Action? TerminalAppearanceChanged;
    internal event Action? TerminalColorsChanged;

    internal TerminalColors ResolveTerminalColors() =>
        TerminalColorSchemes.Resolve(TerminalColorScheme, ArcTheme.Manager.IsDark);

    private void NotifyTerminalColorsChanged()
    {
        TerminalColorsChanged?.Invoke();
        TerminalAppearanceChanged?.Invoke();
    }

    public FontFamily ResolveTerminalFontFamily() => TerminalFontFamily.Length == 0
        ? TerminalFonts.DefaultFamily
        : TerminalFonts.Resolve(TerminalFontFamily, FontManager.Current.SystemFonts);

    public List<HostProfile> Hosts { get; set; } =
    [
        new HostProfile
        {
            Name = "localhost",
            Host = "127.0.0.1",
            Port = 22,
            Username = "root",
            Tag = "Local"
        }
    ];

    public AiSettings Ai { get; set; } = new();

    public static AppSettings Load(ISettingsStore store)
    {
        var json = store.Read();
        var settings = json is null ? new AppSettings()
            : JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings)
                ?? throw new JsonException(AppLangResources.Get(AppLangResourceKind.EmptySettingsFile));
        settings._store = store;
        if (json is null)
        {
            return settings;
        }
        store.PopulateSecrets(settings);

        // 旧原型直接写入 Password / ApiKey。只在加载边界导入一次；
        // 新密文就绪后才原子替换原文件，迁移失败时原始数据仍可恢复。
        if (settings.CredentialRevision is null && settings.ImportPlaintextSecrets(json))
        {
            store.SaveConfiguration(settings);
        }
        return settings;
    }

    private bool ImportPlaintextSecrets(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var migrate = false;
        if (root.TryGetProperty(nameof(Ai), out var ai) && ai.TryGetProperty("ApiKey", out var key))
        {
            Ai.ApiKey = key.GetString() ?? string.Empty;
            migrate = true;
        }
        if (root.TryGetProperty(nameof(Hosts), out var hosts))
        {
            var index = 0;
            foreach (var host in hosts.EnumerateArray())
            {
                if (host.TryGetProperty("Password", out var password))
                {
                    Hosts[index].Password = password.GetString() ?? string.Empty;
                    migrate = true;
                }
                index++;
            }
        }
        return migrate;
    }

    internal string ToJson() => JsonSerializer.Serialize(this, AppSettingsJsonContext.Default.AppSettings);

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
            _store.Write(ToJson());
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
                IsMaximized = true
            };
        }
        return new WindowPlacement
        {
            X = window.Position.X,
            Y = window.Position.Y,
            Width = window.ClientSize.Width,
            Height = window.ClientSize.Height,
            IsMaximized = maximized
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
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext
{
}
