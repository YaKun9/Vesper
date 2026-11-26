using System.Globalization;
using Avalonia.Input;
using Avalonia.Interactivity;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Vesper.Settings;

namespace Vesper.Views;

public partial class GlobalSettingsWindow : ArcWindow
{
    public GlobalSettingsWindow()
    {
        InitializeComponent();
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
