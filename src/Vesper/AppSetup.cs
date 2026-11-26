using Avalonia;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Fonts;
using TKCode.Arc.Localization;
using Vesper.Settings;

namespace Vesper;

public static class AppSetup
{
    internal static IReadOnlyDictionary<LanguageTag, string> Languages { get; } = new Dictionary<LanguageTag, string>
    {
        [LanguageTags.ZhCN] = "简体中文",
        [LanguageTags.ZhTW] = "繁體中文",
        [LanguageTags.EnUS] = "English"
    };

    public static AppBuilder UseArcApp(this AppBuilder builder) =>
        builder.WithInterFont()
               .WithArcFonts()
               .UseArc(arc => arc
                   .UseArcControls()
                   .UseArcDock()
                   .UseArcMarkdown()
                   .UseArcHighlighting()
                   .UseLanguages(LanguageTag.Parse(AppSettings.Current.Language), Languages.Keys)
                   .WithTheme(theme => theme
                       .Appearance(AppSettings.Current.Appearance)
                       .Token(nameof(ArcDesignTokenKind.TypeXS), "11")
                       .Token(nameof(ArcDesignTokenKind.TypeSM), "12")
                       .Token(nameof(ArcDesignTokenKind.TypeBase), "13")
                       .Token(nameof(ArcDesignTokenKind.TypeLG), "15")
                       .Token(MarkdownTokens.Identity, nameof(MarkdownTokenKind.BlockGap), "8")
                       .Token(nameof(ArcDesignTokenKind.ControlSizeSM), "28")
                       .Token(nameof(ArcDesignTokenKind.ControlSizeMD), "32")
                       .Token(nameof(ArcDesignTokenKind.RadiusControl), "6")
                       .Token(nameof(ArcDesignTokenKind.RadiusPanel), "8")
                       .Token(nameof(ArcDesignTokenKind.RadiusSurface), "8")
                       .Token(ButtonTokens.Identity, nameof(ButtonTokenKind.InlinePaddingSM), "8,0")
                       .Token(ButtonTokens.Identity, nameof(ButtonTokenKind.FocusRingRadius), "10")
                       .Token(BadgeTokens.Identity, nameof(BadgeTokenKind.PillHeightSM), "18")
                       .Token(BadgeTokens.Identity, nameof(BadgeTokenKind.InlinePaddingSM), "4,0")
                       .Token(ThemeSwitcherTokens.Identity, nameof(ThemeSwitcherTokenKind.IconOnlyExtent), "28")
                       .Token(ThemeSwitcherTokens.Identity, nameof(ThemeSwitcherTokenKind.IconOnlyRadius), "6")
                       // 保持 3px 轨道内边距，并让两种滑块宽度都准确抵达轨道右端。
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.TrackWidth), "34")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.TrackHeight), "18")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbSize), "12")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbStretchedWidth), "16")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbOnOffset), "16")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbOnPressedOffset), "12")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.LabelMargin), "6,0,0,0")));
}
