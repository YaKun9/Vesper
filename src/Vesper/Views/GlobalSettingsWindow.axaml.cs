using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using TKCode.Arc;
using TKCode.Arc.Localization;
using TKCode.Terminal.Core;
using Vesper.Localization;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Views;

public partial class GlobalSettingsWindow : ArcWindow
{
    private readonly AppSettings _settings = AppSettings.Current;
    private TerminalCore? _previewCore;

    public GlobalSettingsWindow()
    {
        InitializeComponent();
        ActualThemeVariantChanged += (_, _) => SyncThemeSwitch();
        ThemeSwitch.IsCheckedChanged += OnThemeSwitchChanged;
        SyncThemeSwitch();

        TerminalFontPicker.FilterPredicate = (item, query) =>
        {
            return item is TerminalFontOption option &&
                TerminalFontPicker.TextSelector?.Invoke(option) is { } label &&
                label.ContainsIgnoreCase(query);
        };

        InterfaceFontPicker.FilterPredicate = (item, query) =>
        {
            return InterfaceFontPicker.TextSelector?.Invoke(item) is { } label && label.ContainsIgnoreCase(query);
        };
        InterfaceFontSizePicker.TextSelector = static item => $"{(int)item!} px";

        var fontSizeCount = AppSettings.MaximumTerminalFontSize - AppSettings.MinimumTerminalFontSize + 1;
        TerminalFontSizePicker.ItemsSource = Enumerable.Range(AppSettings.MinimumTerminalFontSize, fontSizeCount).Select(static size => (double)size).ToArray();
        TerminalFontSizePicker.TextSelector = static item => $"{((double)item!).ToString("0", CultureInfo.CurrentCulture)} px";

        TerminalLineHeightPicker.ItemsSource = IncludeCurrent([1.0, 1.15, 1.25, 1.4], _settings.TerminalLineHeight);
        TerminalLineHeightPicker.TextSelector = static item => ((double)item!).ToString("0.0#", CultureInfo.CurrentCulture);
        TerminalContrastPicker.ItemsSource = IncludeCurrent([1.0, 4.5, 7.0], _settings.TerminalMinimumContrastRatio);
        TerminalScrollbackPicker.ItemsSource = IncludeCurrent([2000, 5000, 10000, 50000], _settings.TerminalScrollbackLines);
        TerminalScrollbackPicker.TextSelector = static item => ((int)item!).ToString("N0", CultureInfo.CurrentCulture);

        LanguagePicker.SelectedValue = ArcLanguage.Current;
        LanguagePicker.SelectionChanged += (_, _) =>
        {
            if (LanguagePicker.SelectedValue is LanguageTag language && language != ArcLanguage.Current)
            {
                ArcLanguage.Set(language);
                _settings.Language = language.Value;
                _settings.TrySavePreferences();
            }
        };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var settings = (GlobalSettingsViewModel)DataContext!;
        settings.PropertyChanged += OnSectionChanged;
        _settings.TerminalAppearanceChanged += UpdateTerminalPreview;
        UpdateTerminalPreview();

        ArcLanguage.Changed += OnLanguageChanged;
        LanguagePicker.SelectedValue = ArcLanguage.Current;
        settings.RefreshLanguage();
    }

    protected override void OnClosed(EventArgs e)
    {
        _settings.TerminalAppearanceChanged -= UpdateTerminalPreview;
        ModelMenu.IsOpen = false;
        var settings = (GlobalSettingsViewModel)DataContext!;
        settings.PropertyChanged -= OnSectionChanged;
        settings.Ai.CancelRequests();
        _previewCore?.Dispose();
        ArcLanguage.Changed -= OnLanguageChanged;
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e is { Key: Key.Escape, Handled: false })
        {
            e.Handled = true;
            if (DataContext is GlobalSettingsViewModel { ShowsKnownHosts: true } settings)
            {
                settings.SelectSectionCommand.Execute(SettingsSection.Terminal);
                return;
            }
            if (DataContext is GlobalSettingsViewModel { ShowsCommands: true } commands)
            {
                commands.SelectSectionCommand.Execute(SettingsSection.Ai);
                return;
            }
            Close();
        }
    }

    private static T[] IncludeCurrent<T>(T[] values, T current)
    {
        // 保留配置里已有的合法自定义值，让下拉框在预设之外仍能显示当前值。
        if (values.Contains(current))
        {
            return values;
        }

        return [.. values.Append(current).Order()];
    }

    private void OnSectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GlobalSettingsViewModel.ShowsTerminal) or nameof(GlobalSettingsViewModel.ShowsKnownHosts))
        {
            UpdateTerminalPreview();
        }
    }

    private void UpdateTerminalPreview()
    {
        if (DataContext is not GlobalSettingsViewModel { ShowsTerminal: true, ShowsKnownHosts: false })
        {
            return;
        }
        if (_previewCore is null)
        {
            var options = new TerminalCoreOptions(new TerminalSize(40, 2, 0, 0));
            _previewCore = TerminalCore.Create(in options, NullTerminalEffects.Instance);
            _previewCore.Write("\x1b[?25l\x1b[32mdev@host\x1b[0m:\x1b[34m~/app\x1b[0m $ \x1b[33mtail\x1b[0m \x1b[35m-n 1\x1b[0m \x1b[36mapp.log\x1b[0m\r\n\x1b[32mOK\x1b[0m  Vesper · Aa 0123 中 ──┤"u8);
        }
        TerminalPreview.FontFamily = _settings.ResolveTerminalFontFamily();
        TerminalPreview.FontSize = _settings.TerminalFontSize;
        TerminalPreview.LineHeight = _settings.TerminalLineHeight;
        TerminalPreview.MinimumContrastRatio = _settings.TerminalMinimumContrastRatio;

        var colors = _settings.ResolveTerminalColors();
        _previewCore.SetDefaultColors(colors.Palette, colors.Scheme);
        TerminalPreview.Snapshot = _previewCore.CaptureFrame(force: true);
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
        // 跟随系统时也会回填开关；不能把这次回填当作用户手动切换主题。
        if (isDark != (ActualThemeVariant == ThemeVariant.Dark))
        {
            ArcTheme.Apply(theme => theme.Appearance(isDark ? ArcAppearance.Dark : ArcAppearance.Light));
        }
    }

    private async void OnFetchModels(object? sender, RoutedEventArgs e)
    {
        var editor = ((GlobalSettingsViewModel)DataContext!).Ai;
        if (!editor.FetchModelsCommand.CanExecute(null))
        {
            return;
        }
        await editor.FetchModelsCommand.ExecuteAsync(null);
        if (editor.Models.Length > 0 && ModelInput.IsEffectivelyVisible && IsVisible)
        {
            // MenuSurface 会一次性展开所有行。复用斜杠菜单的有界列表，输入框仍允许手填任意模型。
            ModelMenu.IsOpen = true;
            ModelList.SelectedIndex = 0;
            ModelList.ScrollIntoView(0);
            ModelList.Focus();
        }
    }

    private void OnModelTapped(object? sender, TappedEventArgs e) => SelectModel((string)((Control)sender!).DataContext!);

    private void OnModelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && ModelList.SelectedItem is string model)
        {
            e.Handled = true;
            SelectModel(model);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ModelMenu.IsOpen = false;
            ModelDirectoryButton.Focus();
        }
    }

    private void SelectModel(string model)
    {
        ((GlobalSettingsViewModel)DataContext!).Ai.Model = model;
        ModelMenu.IsOpen = false;
        ModelDirectoryButton.Focus();
    }

    private async void OnRevokeHost(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: KnownHostEntry entry })
        {
            var action = AppLangResources.Get(AppLangResourceKind.RevokeHostTrust);
            var notice = AppLangResources.Format(AppLangResourceKind.RevokeHostTrustNotice, entry.Endpoint);
            if (await Dialog.ConfirmAsync(this, action, notice, action, AppLangResources.Get(AppLangResourceKind.Cancel), isDanger: true))
            {
                // 确认期间记录可能已被替换，仍按用户看到的公钥和修订号撤销信任。
                await ((GlobalSettingsViewModel)DataContext!).RevokeHostAsync(entry);
            }
        }
    }

    private void OnResetLayout(object? sender, RoutedEventArgs e) => Close(true);
}
