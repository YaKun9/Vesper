using Avalonia.Media;
using Avalonia.Media.Fonts;
using TKCode.Terminal.Avalonia;

namespace Vesper.Settings;

internal static class TerminalFonts
{
    // GeistMonoFontCollection 注册这个来源，FamilyNames 只会保留字体名称。
    private const string EmbeddedGeistMono = "fonts:GeistMono#Geist Mono";

    private static readonly string[] _recommendations =
    [
        "jetbrainsmono",
        "jetbrainsmononl",
        "firacode",
        "cascadiamono",
        "caskaydiamono",
        "cascadiacode",
        "caskaydiacove",
        "sfmono",
        "menlo",
        "monaco",
        "meslolgs",
        "maplemono",
        "sarasamonosc",
        "lxgwwenkaimono",
        "hack",
        "sourcecodepro",
        "saucecodepro",
        "ibmplexmono",
        "consolas",
        "ubuntumono",
        "dejavusansmono",
        "liberationmono",
        "couriernew",
    ];

    internal static FontFamily DefaultFamily { get; } = TerminalView.FontFamilyProperty.GetDefaultValue(typeof(TerminalView));

    private static string DefaultChain { get; } = string.Join(", ", DefaultFamily.FamilyNames.Skip(1).Prepend(EmbeddedGeistMono));

    internal static FontFamily Resolve(string preference, IFontCollection installed)
    {
        var families = preference.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            // Avalonia 会把 # 解释为字体资源定位符，$Default 则会提前结束等宽回退。
            .Where(name => !name.Contains('#') && !name.EqualsIgnoreCase(FontFamily.DefaultFontFamilyName))
            .Select(name => ResolveSystemName(installed, name)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        return families.Length == 0 ? DefaultFamily : new FontFamily(string.Join(", ", families.Append(DefaultChain)));
    }

    internal static IEnumerable<string> GetInstalledFontNames(IFontCollection installed)
    {
        return installed.Select(family => family.Name)
            .Where(name =>
            {
                return name.HasValue() &&
                    !name.Any(char.IsControl) &&
                    !name.Contains('#') &&
                    !name.EqualsIgnoreCase(FontFamily.DefaultFontFamilyName);
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name => (Name: name, Rank: GetRecommendationRank(name)))
            .OrderBy(font => font.Rank < 0 ? int.MaxValue : font.Rank)
            .ThenBy(font => font.Name, StringComparer.OrdinalIgnoreCase)
            .Select(font => font.Name);
    }

    private static string? ResolveSystemName(IFontCollection installed, string name)
    {
        var listed = installed.FirstOrDefault(family => family.Name.EqualsIgnoreCase(name));
        if (!installed.TryGetGlyphTypeface(listed?.Name ?? name, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, out var face))
        {
            return null;
        }

        // 系统可能列出 Nerd Font 的全名，但组合字体要使用字形实际报告的短族名。
        var matchesFamily = listed is not null || face.FamilyName.EqualsIgnoreCase(name);
        return matchesFamily ? face.FamilyName : null;
    }

    private static int GetRecommendationRank(string name)
    {
        var key = string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        if (key.EndsWithOrdinal("nerdfontpropo") || key.EndsWithOrdinal("nfp"))
        {
            return -1;
        }

        return Array.FindIndex(_recommendations, family =>
        {
            return key == family ||
                key.StartsWithOrdinal(family + "nerdfont") ||
                key.StartsWithOrdinal(family + "nf");
        });
    }
}
