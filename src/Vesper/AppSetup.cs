using Avalonia;
using Vesper.Settings;
using TKCode.Arc;
using TKCode.Arc.Fonts;

namespace Vesper;

public static class AppSetup
{
    public static AppBuilder UseArcApp(this AppBuilder builder) =>
        builder.WithInterFont()
               .WithArcFonts()
               .UseArc(arc => arc
                   .UseArcControls()
                   .UseArcDock()
                   .UseArcMarkdown()
                   .UseArcHighlighting()
                   .WithTheme(theme => theme.Appearance(AppSettings.Current.Appearance)));
}
