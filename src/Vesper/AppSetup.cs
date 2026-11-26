using Avalonia;
using Vesper.Settings;
using TKCode.Arc;
using TKCode.Arc.Fonts;
using TKCode.Arc.Localization;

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
                   .WithTheme(theme => theme.Appearance(AppSettings.Current.Appearance)));
}
