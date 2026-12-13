using Avalonia.Media;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;

namespace Vesper.Settings;

internal static class VesperTheme
{
    // 复用 Assets/vesper-glyph.svg 的路径，F0 保留耳朵与眼睛的奇偶镂空。
    private const string GlyphPath = """
        F0
        M 5.03 12.69 C 2.64 11.23 1.65 8.34 2.14 5.53 C 2.46 3.73 3.42 2.97 4.68 3.39 C 7.19 4.22 9.43 6.45 10.55 8.74 C 11.8 8.44 13.08 8.49 14.17 8.88 C 15.51 7.21 17.34 5.92 19.01 5.72 C 20.42 5.54 21.13 6.72 21.1 8.35 C 21.02 10.77 20.05 12.66 18.43 13.65 C 19.15 14.69 20.03 15.48 20.63 16.1 C 19.6 18.84 16.19 20.89 12.03 21.03 C 7.62 21.19 4.26 19.35 3.2 16.61 C 3.92 15.28 4.55 13.95 5.03 12.69 Z
        M 5.55 11.02 C 6.3 10.38 7.38 9.82 8.43 9.52 C 7.55 7.91 6.25 6.61 4.46 5.7 C 3.85 7.02 4.21 9.7 5.55 11.02 Z
        M 15.77 9.62 C 16.64 10.22 17.26 10.99 17.77 11.88 C 18.99 10.79 19.56 9.23 19.17 7.47 C 17.94 7.82 16.66 8.59 15.77 9.62 Z
        M 6.21 15.55 C 5.83 16.38 6.89 17.04 7.37 16.25 C 7.98 15.27 8.92 15.27 9.51 16.25 C 9.99 17.04 11.07 16.38 10.67 15.55 C 9.69 13.5 7.19 13.5 6.21 15.55 Z
        M 12.67 15.55 C 12.28 16.38 13.35 17.04 13.83 16.25 C 14.42 15.27 15.38 15.27 15.97 16.25 C 16.45 17.04 17.52 16.38 17.13 15.55 C 16.15 13.5 13.65 13.5 12.67 15.55 Z
        M 20.45 .5 C 20.8 1.82 21.18 2.2 22.5 2.55 C 21.18 2.9 20.8 3.28 20.45 4.6 C 20.1 3.28 19.72 2.9 18.4 2.55 C 19.72 2.2 20.1 1.82 20.45 .5 Z
        """;

    public static StreamGeometry Glyph => field ??= StreamGeometry.Parse(GlyphPath);

    internal static void Configure(ArcThemeBuilder theme)
    {
        var slate = ArcThemePreset.Create("vesper-slate", preset =>
        {
            preset.ForLight(light =>
            {
                light
                    .Token(nameof(ArcDesignTokenKind.Background), "#EEF3F9")
                    .Token(nameof(ArcDesignTokenKind.Surface), "#FFFFFF")
                    .Token(nameof(ArcDesignTokenKind.SurfaceRaised), "#FFFFFF")
                    .Token(nameof(ArcDesignTokenKind.SurfaceMuted), "#F4F7FB")
                    .Token(nameof(ArcDesignTokenKind.BorderSubtle), "#DCE3EE")
                    .Token(nameof(ArcDesignTokenKind.Border), "#CBD5E1")
                    .Token(nameof(ArcDesignTokenKind.BorderStrong), "#94A3B8")
                    .Token(nameof(ArcDesignTokenKind.Foreground), "#0E1525")
                    .Token(nameof(ArcDesignTokenKind.TextSecondary), "#475569")
                    .Token(nameof(ArcDesignTokenKind.TextMuted), "#5D6D84");
            });
            preset.ForDark(dark =>
            {
                dark
                    .Token(nameof(ArcDesignTokenKind.Background), "#090E1A")
                    .Token(nameof(ArcDesignTokenKind.Surface), "#0E1525")
                    .Token(nameof(ArcDesignTokenKind.SurfaceRaised), "#192434")
                    .Token(nameof(ArcDesignTokenKind.SurfaceMuted), "#142031")
                    .Token(nameof(ArcDesignTokenKind.BorderSubtle), "#223247")
                    .Token(nameof(ArcDesignTokenKind.Border), "#30455C")
                    .Token(nameof(ArcDesignTokenKind.BorderStrong), "#48617A")
                    .Token(nameof(ArcDesignTokenKind.Foreground), "#EEF3F9")
                    .Token(nameof(ArcDesignTokenKind.TextSecondary), "#9AB0C1")
                    .Token(nameof(ArcDesignTokenKind.TextMuted), "#7F8FA5");
            });
        });
        theme.Accent(Color.Parse("#3F729B")).Preset(slate);
    }
}
