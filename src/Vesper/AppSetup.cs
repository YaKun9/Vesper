using Avalonia;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Fonts;
using TKCode.Arc.Localization;
using Vesper.Localization;
using Vesper.Settings;

namespace Vesper;

public static class AppSetup
{
    internal static IReadOnlyList<LanguageTag> Languages { get; } =
        [LanguageTags.ZhCN, LanguageTags.EnUS];

    private static LanguageTag ResolveInitialLanguage()
    {
        var settings = AppSettings.Current;
        if (LanguageTag.TryParse(settings.Language, out var saved) && Languages.Contains(saved))
        {
            return saved;
        }

        settings.Language = LanguageTags.ZhCN.Value;
        settings.TrySavePreferences();
        return LanguageTags.ZhCN;
    }

    public static AppBuilder UseArcApp(this AppBuilder builder) =>
        builder.WithInterFont()
               .WithArcFonts()
               .UseArc(arc => arc
                   .UseArcControls()
                   .UseArcDock()
                   .UseArcMarkdown()
                   .UseArcHighlighting()
                   .UsePackage(nameof(Vesper), package => package.AddLanguages([AppLangResources.Catalog]))
                   .UseLanguages(ResolveInitialLanguage(), Languages)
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
                       // 保持 3px 轨道内边距，并让两种滑块宽度都准确抵达轨道右端。
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.TrackWidth), "34")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.TrackHeight), "18")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbSize), "12")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbStretchedWidth), "16")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbOnOffset), "16")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.ThumbOnPressedOffset), "12")
                       .Token(SwitchTokens.Identity, nameof(SwitchTokenKind.LabelMargin), "6,0,0,0")));
}
