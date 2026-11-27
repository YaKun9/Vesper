using TKCode.Terminal.Core;

namespace Vesper.Settings;

internal sealed record TerminalColors(ColorScheme Scheme, TerminalPalette Palette);

internal static class TerminalColorSchemes
{
    internal const string FollowApp = nameof(FollowApp);

    private static readonly TerminalColors _appLight = Create(ColorScheme.Light, 0x24292F, 0xFAFBFC, 0x0550AE,
        [
            0x24292F, 0xB4232A, 0x116329, 0x755500, 0x0550AE, 0x7442A6, 0x006B73, 0x54606D,
            0x5D6875, 0xA40E26, 0x1A7036, 0x805700, 0x075ABD, 0x813BA2, 0x006D79, 0x414B56
        ]);

    private static readonly TerminalColors _appDark = Create(ColorScheme.Dark, 0xE6EDF3, 0x11151C, 0x79C0FF,
        [
            0x76808D, 0xFF7B72, 0x7EE787, 0xEAC55F, 0x79C0FF, 0xD2A8FF, 0x56D4DD, 0xCDD7E2,
            0x9AA7B6, 0xFFA198, 0xAFF5B4, 0xF8DE8A, 0xA5D6FF, 0xE2C5FF, 0x92E5EB, 0xF0F6FC
        ]);

    // Named palettes use the corresponding Ghostty presets from iTerm2-Color-Schemes.
    private static readonly Dictionary<string, (string Label, TerminalColors Colors)> _presets = new(StringComparer.Ordinal)
    {
        ["OneDark"] = ("One Dark", Create(ColorScheme.Dark, 0xABB2BF, 0x21252B, 0x528BFF,
            [
                0x21252B, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xABB2BF,
                0x767676, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xABB2BF
            ])),
        ["TokyoNight"] = ("Tokyo Night", Create(ColorScheme.Dark, 0xC0CAF5, 0x1A1B26, 0xC0CAF5,
            [
                0x15161E, 0xF7768E, 0x9ECE6A, 0xE0AF68, 0x7AA2F7, 0xBB9AF7, 0x7DCFFF, 0xA9B1D6,
                0x414868, 0xF7768E, 0x9ECE6A, 0xE0AF68, 0x7AA2F7, 0xBB9AF7, 0x7DCFFF, 0xC0CAF5
            ])),
        ["CatppuccinMocha"] = ("Catppuccin Mocha", Create(ColorScheme.Dark, 0xCDD6F4, 0x1E1E2E, 0xF5E0DC,
            [
                0x45475A, 0xF38BA8, 0xA6E3A1, 0xF9E2AF, 0x89B4FA, 0xF5C2E7, 0x94E2D5, 0xBAC2DE,
                0x585B70, 0xF7AEC2, 0xC2ECBF, 0xFCD682, 0xAECCFC, 0xF398DA, 0xB1EAE1, 0xA6ADC8
            ])),
        ["Dracula"] = ("Dracula", Create(ColorScheme.Dark, 0xF8F8F2, 0x282A36, 0xF8F8F2,
            [
                0x21222C, 0xFF5555, 0x50FA7B, 0xF1FA8C, 0xBD93F9, 0xFF79C6, 0x8BE9FD, 0xF8F8F2,
                0x6272A4, 0xFF6E6E, 0x69FF94, 0xFFFFA5, 0xD6ACFF, 0xFF92DF, 0xA4FFFF, 0xFFFFFF
            ])),
        ["Nord"] = ("Nord", Create(ColorScheme.Dark, 0xD8DEE9, 0x2E3440, 0xECEFF4,
            [
                0x3B4252, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x88C0D0, 0xE5E9F0,
                0x596377, 0xBF616A, 0xA3BE8C, 0xEBCB8B, 0x81A1C1, 0xB48EAD, 0x8FBCBB, 0xECEFF4
            ])),
        ["SolarizedDark"] = ("Solarized Dark", Create(ColorScheme.Dark, 0x839496, 0x002B36, 0x839496,
            [
                0x073642, 0xDC322F, 0x859900, 0xB58900, 0x268BD2, 0xD33682, 0x2AA198, 0xEEE8D5,
                0x335E69, 0xCB4B16, 0x586E75, 0x657B83, 0x839496, 0x6C71C4, 0x93A1A1, 0xFDF6E3
            ])),
        ["GitHubLight"] = ("GitHub Light", Create(ColorScheme.Light, 0x1F2328, 0xFFFFFF, 0x0969DA,
            [
                0x24292F, 0xCF222E, 0x116329, 0x4D2D00, 0x0969DA, 0x8250DF, 0x1B7C83, 0x6E7781,
                0x57606A, 0xA40E26, 0x1A7F37, 0x633C01, 0x218BFF, 0xA475F9, 0x3192AA, 0x8C959F
            ]))
    };

    internal static IReadOnlyList<string> Options { get; } = [FollowApp, .. _presets.Keys];

    internal static bool Contains(string? id) => id is not null && (id == FollowApp || _presets.ContainsKey(id));

    internal static string GetPresetLabel(string id) => _presets[id].Label;

    internal static TerminalColors Resolve(string id, bool isDark)
    {
        if (id == FollowApp)
        {
            return isDark ? _appDark : _appLight;
        }

        return _presets[id].Colors;
    }

    private static TerminalColors Create(ColorScheme scheme, int foreground, int background, int cursor, ReadOnlySpan<int> ansi)
    {
        var colors = new TerminalRgb[256];
        for (var i = 0; i < ansi.Length; i++)
        {
            colors[i] = ToRgb(ansi[i]);
        }

        ReadOnlySpan<byte> cube = [0, 95, 135, 175, 215, 255];
        var index = 16;
        foreach (var red in cube)
        {
            foreach (var green in cube)
            {
                foreach (var blue in cube)
                {
                    colors[index++] = new TerminalRgb(red, green, blue);
                }
            }
        }

        for (var gray = 8; gray <= 238; gray += 10)
        {
            var level = (byte)gray;
            colors[index++] = new TerminalRgb(level, level, level);
        }

        return new TerminalColors(scheme, new TerminalPalette(ToRgb(foreground), ToRgb(background), ToRgb(cursor), colors));
    }

    private static TerminalRgb ToRgb(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
