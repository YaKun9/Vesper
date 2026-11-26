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

        TerminalFontPicker.FilterPredicate = (item, query) => item is TerminalFontOption option &&
            (TerminalFontPicker.TextSelector?.Invoke(option) is { } label &&
             label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             option.ResolvedFamily.Contains(query, StringComparison.OrdinalIgnoreCase));

        TerminalFontSizePicker.ItemsSource = Enumerable.Range(
                AppSettings.MinimumTerminalFontSize,
                AppSettings.MaximumTerminalFontSize - AppSettings.MinimumTerminalFontSize + 1)
            .Select(static size => (double)size)
            .ToArray();
        TerminalFontSizePicker.TextSelector =
            static item => $"{((double)item!).ToString("0", CultureInfo.CurrentCulture)} px";

        LanguagePicker.SelectedValue = ArcLanguage.Current;
        LanguagePicker.SelectionChanged += (_, _) =>
        {
            if (LanguagePicker.SelectedValue is LanguageTag language && language != ArcLanguage.Current)
            {
                ArcLanguage.Set(language);
                AppSettings.Current.Language = language.Value;
                AppSettings.Current.TrySavePreferences();
            }
        };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ArcLanguage.Changed += OnLanguageChanged;
        LanguagePicker.SelectedValue = ArcLanguage.Current;
        ((GlobalSettingsViewModel)DataContext!).RefreshLanguage();
    }

    protected override void OnClosed(EventArgs e)
    {
        ArcLanguage.Changed -= OnLanguageChanged;
        base.OnClosed(e);
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        LanguagePicker.SelectedValue = e.NewLanguage;
        ((GlobalSettingsViewModel)DataContext!).RefreshLanguage();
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
