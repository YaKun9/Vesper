using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public enum SettingsSection
{
    Appearance,
    Ai,
    Workspace
}

public sealed partial class GlobalSettingsViewModel : ObservableObject
{
    private readonly SessionManager _sessionManager;
    private readonly OpsAgentService _agent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsAppearance))]
    [NotifyPropertyChangedFor(nameof(ShowsAi))]
    [NotifyPropertyChangedFor(nameof(ShowsWorkspace))]
    private SettingsSection _selectedSection = SettingsSection.Appearance;

    public bool ShowsAppearance => SelectedSection == SettingsSection.Appearance;
    public bool ShowsAi => SelectedSection == SettingsSection.Ai;
    public bool ShowsWorkspace => SelectedSection == SettingsSection.Workspace;

    public double TerminalFontSize
    {
        get => AppSettings.Current.TerminalFontSize;
        set
        {
            var settings = AppSettings.Current;
            var previous = settings.TerminalFontSize;
            settings.TerminalFontSize = value;
            if (settings.TerminalFontSize != previous)
            {
                settings.TrySavePreferences();
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty]
    private string _aiEndpoint;

    [ObservableProperty]
    private string _aiModel;

    [ObservableProperty]
    private string _aiApiKey;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    internal GlobalSettingsViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        _sessionManager = sessionManager;
        _agent = agent;

        var ai = AppSettings.Current.Ai;
        _aiEndpoint = ai.Endpoint;
        _aiModel = ai.Model;
        _aiApiKey = ai.ApiKey;
    }

    [RelayCommand]
    private void SelectSection(SettingsSection section) => SelectedSection = section;

    [RelayCommand]
    private void SaveAiSettings()
    {
        var settings = AppSettings.Current;
        var previous = settings.Ai;
        settings.Ai = new AiSettings
        {
            Endpoint = AiEndpoint.Trim(),
            Model = AiModel.Trim(),
            ApiKey = AiApiKey.Trim()
        };

        try
        {
            settings.Save();
        }
        catch (Exception ex)
        {
            settings.Ai = previous;
            _sessionManager.AppendLog("Settings", $"保存 AI 配置或加密密钥失败：{ex.Message}", LogLevel.Error);
            SaveStatus = "保存 AI 配置或加密密钥失败，请查看运维日志。";
            return;
        }

        _sessionManager.AppendLog("AI", $"已保存 AI 配置与加密密钥：{AiModel} @ {AiEndpoint}", LogLevel.Success);
        _agent.ResetAllSessions();
        SaveStatus = "AI 配置已保存并应用。";
    }
}
