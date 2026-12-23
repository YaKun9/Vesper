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
using Vesper.Models;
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
            return item is TerminalFontOption option && TerminalFontPicker.TextSelector?.Invoke(option) is { } label && label.ContainsIgnoreCase(query);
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

        DefaultPicker.FilterPredicate = (item, query) => item is AiDefaultOption option && option.Label.ContainsIgnoreCase(query);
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

    internal void OpenAiSettings(bool addService = false)
    {
        var settings = (GlobalSettingsViewModel)DataContext!;
        settings.SelectSectionCommand.Execute(SettingsSection.Ai);
        var profile = _settings.Ai.Services.Find(item => item.ServiceId == _settings.Ai.DefaultModel?.ServiceId) ?? _settings.Ai.Services.FirstOrDefault();
        if (addService || profile is not null)
        {
            settings.OpenServiceCommand.Execute(addService ? null : profile);
        }
    }

    internal async Task<bool> CanLeaveServiceAsync()
    {
        var settings = (GlobalSettingsViewModel)DataContext!;
        if (!settings.Catalog.Editing || !settings.Ai.HasEdits)
        {
            return true;
        }
        var action = AppLangResources.Get(AppLangResourceKind.ModelDiscard);
        return await Dialog.ConfirmAsync(this, action, AppLangResources.Get(AppLangResourceKind.ModelDiscardWarning), action, AppLangResources.Get(AppLangResourceKind.Cancel), isDanger: true);
    }

    internal async Task BackToAiAsync()
    {
        if (await CanLeaveServiceAsync())
        {
            ((GlobalSettingsViewModel)DataContext!).SelectSectionCommand.Execute(SettingsSection.Ai);
        }
    }

    internal async Task SaveServiceAsync()
    {
        var settings = (GlobalSettingsViewModel)DataContext!;
        var catalog = settings.Catalog;
        if (catalog.Prepare() is not { } next)
        {
            return;
        }
        var count = catalog.Main.Conversations.CountAffected(next);
        if (count > 0)
        {
            var save = AppLangResources.Get(AppLangResourceKind.SaveAndApply);
            var notice = AppLangResources.Format(AppLangResourceKind.CatalogApplyWarning, count);
            if (!await Dialog.ConfirmAsync(this, save, notice, save, AppLangResources.Get(AppLangResourceKind.Cancel), isDanger: true))
            {
                return;
            }
        }
        catalog.Apply(next, count);
        if (!catalog.Editing)
        {
            settings.OpenServiceCommand.Execute(next.Services.Single(item => item.ServiceId == settings.Ai.ServiceId));
            Toast.Show(this, AppLangResources.Get(AppLangResourceKind.AiSettingsSaved), ToastKind.Success);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var settings = (GlobalSettingsViewModel)DataContext!;
        settings.PropertyChanged += OnSectionChanged;
        HistorySwitch.IsChecked = settings.Catalog.SaveHistory;
        HistorySwitch.IsCheckedChanged += OnHistoryChanged;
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
        HistorySwitch.IsCheckedChanged -= OnHistoryChanged;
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
            if (DataContext is GlobalSettingsViewModel { ShowsCommands: true } or GlobalSettingsViewModel { Catalog.Editing: true })
            {
                ReturnToAi();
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
        if (e.PropertyName == nameof(GlobalSettingsViewModel.Ai))
        {
            EditorScroll.ScrollToHome();
        }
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

    private void OnEditService(object? sender, RoutedEventArgs e)
    {
        var row = (AiServiceRow)((Control)sender!).DataContext!;
        ((GlobalSettingsViewModel)DataContext!).OpenServiceCommand.Execute(row.Profile);
    }

    private void OnToggleSettingsSidebar(object? sender, RoutedEventArgs e) => SettingsSidebar.IsVisible = !SettingsSidebar.IsVisible;

    private async void OnSelectSection(object? sender, RoutedEventArgs e)
    {
        var settings = (GlobalSettingsViewModel)DataContext!;
        var section = (SettingsSection)((TKCode.Arc.Button)sender!).CommandParameter!;
        if (section == SettingsSection.Ai && !settings.Catalog.Editing)
        {
            OpenAiSettings();
        }
        else if (await CanLeaveServiceAsync())
        {
            settings.SelectSectionCommand.Execute(section);
        }
    }

    private async void ReturnToAi()
    {
        var settings = (GlobalSettingsViewModel)DataContext!;
        if (settings.Catalog.EditingConnection && settings.Ai.IsExisting)
        {
            settings.Catalog.ShowModels();
        }
        else
        {
            await BackToAiAsync();
        }
    }

    private void OnConnectionBack(object? sender, RoutedEventArgs e) => ReturnToAi();

    private async void OnSaveService(object? sender, RoutedEventArgs e) => await SaveServiceAsync();

    private async void OnDeleteService(object? sender, RoutedEventArgs e)
    {
        var catalog = ((GlobalSettingsViewModel)DataContext!).Catalog;
        if (catalog.Prepare(remove: true) is not { } next)
        {
            return;
        }
        var name = _settings.Ai.Services.Single(service => service.ServiceId == catalog.Service.ServiceId).Name;
        var action = AppLangResources.Get(AppLangResourceKind.CatalogDeleteService);
        var notice = AppLangResources.Format(AppLangResourceKind.CatalogDeleteNotice, name);
        if (await Dialog.ConfirmAsync(this, action, notice, action, AppLangResources.Get(AppLangResourceKind.Cancel), isDanger: true))
        {
            catalog.Apply(next, 0);
        }
    }

    private async void OnSkills(object? sender, RoutedEventArgs e)
    {
        var main = ((GlobalSettingsViewModel)DataContext!).Catalog.Main;
        await SkillSettingsWindow.ShowAsync(this, main.Conversations.Skills);
    }

    private async void OnMcp(object? sender, RoutedEventArgs e)
    {
        var main = ((GlobalSettingsViewModel)DataContext!).Catalog.Main;
        await McpSettingsWindow.ShowAsync(this, main.Conversations.Mcp);
    }

    private async void OnManageHistory(object? sender, RoutedEventArgs e)
    {
        var catalog = ((GlobalSettingsViewModel)DataContext!).Catalog;
        await ConversationLibrary.ShowAsync(this, catalog.Main);
    }

    private async void OnHistoryChanged(object? sender, RoutedEventArgs e)
    {
        var catalog = ((GlobalSettingsViewModel)DataContext!).Catalog;
        var enabled = HistorySwitch.IsChecked == true;
        if (enabled == catalog.SaveHistory)
        {
            return;
        }
        HistorySwitch.IsEnabled = false;
        try
        {
            if (enabled)
            {
                var action = AppLangResources.Get(AppLangResourceKind.CatalogSaveHistory);
                var notice = AppLangResources.Get(AppLangResourceKind.CatalogSaveNotice);
                if (await Dialog.ConfirmAsync(this, action, notice, AppLangResources.Get(AppLangResourceKind.Save), AppLangResources.Get(AppLangResourceKind.Cancel)))
                {
                    catalog.SetHistory(true);
                }
            }
            else if (catalog.SetHistory(false))
            {
                var action = AppLangResources.Get(AppLangResourceKind.CatalogClearHistory);
                var notice = AppLangResources.Get(AppLangResourceKind.CatalogClearNotice);
                if (await Dialog.ConfirmAsync(this, action, notice, action, AppLangResources.Get(AppLangResourceKind.CatalogKeepHistory), isDanger: true))
                {
                    await catalog.Main.Conversations.DeleteSavedHistoryAsync();
                }
            }
        }
        catch (Exception ex)
        {
            catalog.Error = ex.Message;
        }
        finally
        {
            HistorySwitch.IsChecked = catalog.SaveHistory;
            HistorySwitch.IsEnabled = true;
        }
    }

    private async void OnShowDirectory(object? sender, RoutedEventArgs e) => await ShowDirectoryAsync(refresh: false);

    private async void OnRefreshDirectory(object? sender, RoutedEventArgs e) => await ShowDirectoryAsync(refresh: true);

    private async Task ShowDirectoryAsync(bool refresh)
    {
        var settings = (GlobalSettingsViewModel)DataContext!;
        var editor = settings.Ai;
        if (refresh || editor.Models.Length == 0)
        {
            var request = editor.FetchModelsCommand.ExecuteAsync(null);
            await request;
            if (request != editor.FetchModelsCommand.ExecutionTask)
            {
                return;
            }
        }
        if (editor == settings.Ai && editor.Models.Length > 0 && ModelInput.IsEffectivelyVisible && IsVisible)
        {
            // MenuSurface 会一次性展开所有行。只实例化视口内的候选项，选择后仍由用户决定是否添加。
            ModelMenu.IsOpen = true;
            ModelList.SelectedIndex = 0;
            ModelList.ScrollIntoView(0);
            ModelList.Focus();
        }
    }

    private void OnModelTapped(object? sender, TappedEventArgs e) => SelectModel(((AiModelProfile)((Control)sender!).DataContext!).ModelId);

    private void OnModelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && ModelList.SelectedItem is AiModelProfile model)
        {
            e.Handled = true;
            SelectModel(model.ModelId);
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
