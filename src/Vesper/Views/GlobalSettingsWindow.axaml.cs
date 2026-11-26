using System.Globalization;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class GlobalSettingsWindow : ArcWindow
{
    public GlobalSettingsWindow()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) => SyncThemeSwitch();
        ThemeSwitch.IsCheckedChanged += OnThemeSwitchChanged;
        SyncThemeSwitch();

        TerminalFontPicker.TextSelector = static item => item is TerminalFontOption option ? option.Label : null;
        TerminalFontPicker.FilterPredicate = static (item, query) => item is TerminalFontOption option &&
            (option.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             option.ResolvedFamily.Contains(query, StringComparison.OrdinalIgnoreCase));

        TerminalFontSizePicker.ItemsSource = Enumerable.Range(
                AppSettings.MinimumTerminalFontSize,
                AppSettings.MaximumTerminalFontSize - AppSettings.MinimumTerminalFontSize + 1)
            .Select(static size => (double)size)
            .ToArray();
        TerminalFontSizePicker.TextSelector =
            static item => $"{((double)item!).ToString("0", CultureInfo.CurrentCulture)} px";

        LanguagePicker.TextSelector = item => AppSetup.Languages[(LanguageTag)item!];
        LanguagePicker.ItemsSource = AppSetup.Languages.Keys.ToArray();
        LanguagePicker.SelectedItem = ArcLanguage.Current;
        LanguagePicker.SelectionChanged += (_, _) =>
        {
            var language = (LanguageTag)LanguagePicker.SelectedItem!;
            ArcLanguage.Set(language);
            AppSettings.Current.Language = language.Value;
            AppSettings.Current.TrySavePreferences();
        };
    }

    private void SyncThemeSwitch()
    {
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        ThemeSwitch.IsChecked = isDark;
        LightThemeIcon.Opacity = isDark ? 0.55 : 1;
        DarkThemeIcon.Opacity = isDark ? 1 : 0.55;
    }

    private void OnThemeSwitchChanged(object? sender, RoutedEventArgs e)
    {
        var isDark = ThemeSwitch.IsChecked == true;
        if (isDark != (ActualThemeVariant == ThemeVariant.Dark))
        {
            ArcTheme.Apply(theme => theme.Appearance(isDark ? ArcAppearance.Dark : ArcAppearance.Light));
        }
    }

    private void OnResetLayout(object? sender, RoutedEventArgs e) => Close(true);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !e.Handled)
        {
            e.Handled = true;
            Close();
        }
    }
}
