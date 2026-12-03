using System.Globalization;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Vesper.Settings;

internal static class InterfaceTypography
{
    internal const int MinimumSize = 12;
    internal const int MaximumSize = 18;

    // 每一档分别指定辅助文字、小标题和页面标题。正文、字段、操作文字共用用户选中的字号。
    private static readonly (int Caption, int Heading, int Title)[] _scale =
    [
        (11, 14, 17),
        (11, 15, 18),
        (12, 16, 20),
        (13, 17, 21),
        (13, 18, 22),
        (14, 19, 24),
        (15, 20, 25),
    ];

    internal static void Configure(ArcThemeBuilder theme, AppSettings settings)
    {
        var body = settings.UiFontSize.ToString(CultureInfo.InvariantCulture);
        var (caption, heading, title) = _scale[settings.UiFontSize - MinimumSize];
        var family = settings.UiFontFamily switch
        {
            "" or "Inter" => "fonts:Inter#Inter, $Default",
            "Geist" => "fonts:Geist#Geist, fonts:Inter#Inter, $Default",
            var system => $"{system}, fonts:Inter#Inter, $Default",
        };
        theme.Token(nameof(ArcDesignTokenKind.BodyFontFamily), family)
            .Token(nameof(ArcDesignTokenKind.DisplayFontFamily), family)
            .Token(nameof(ArcDesignTokenKind.TypeXS), caption.ToString(CultureInfo.InvariantCulture))
            .Token(nameof(ArcDesignTokenKind.TypeSM), caption.ToString(CultureInfo.InvariantCulture))
            .Token(nameof(ArcDesignTokenKind.TypeBase), body)
            .Token(nameof(ArcDesignTokenKind.TypeLG), heading.ToString(CultureInfo.InvariantCulture))
            .Token(nameof(ArcDesignTokenKind.TypeXL), title.ToString(CultureInfo.InvariantCulture))
            .Token(DockTabTokens.Identity, nameof(DockTabTokenKind.FontSize), body)
            .Token(DockPaneSwitcherTokens.Identity, nameof(DockPaneSwitcherTokenKind.FontSize), body)
            .Token(TitleBarTokens.Identity, nameof(TitleBarTokenKind.TitleFontSize), caption.ToString(CultureInfo.InvariantCulture));
    }
}
