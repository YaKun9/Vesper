using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public sealed record AiServiceRow(AiServiceProfile Profile, string Status);

public sealed record AiDefaultOption(AiModelRef? Reference, string Label);

public sealed partial class AiCatalogEditor : ObservableObject
{
    private readonly SessionManager _sessionManager;
    private readonly AppSettings _settings = AppSettings.Current;
    private bool _refreshing;
    private AiDefaultOption? _selectedDefault;

    internal AiCatalogEditor(MainViewModel main, SessionManager sessionManager)
    {
        Main = main;
        _sessionManager = sessionManager;
        Refresh();
    }

    [ObservableProperty]
    public partial AiServiceRow[] Services { get; private set; } = [];

    [ObservableProperty]
    public partial AiDefaultOption[] Defaults { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Managing))]
    public partial bool Editing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Managing))]
    public partial bool EditingConnection { get; private set; }

    public bool Managing => Editing && !EditingConnection;

    [ObservableProperty]
    public partial bool ShowDefaultHint { get; private set; }

    [ObservableProperty]
    public partial string? Error { get; internal set; }

    [ObservableProperty]
    public partial AiSettingsEditor Service { get; private set; } = new(null);

    public AiDefaultOption? SelectedDefault
    {
        get => _selectedDefault;
        set
        {
            if (_refreshing || value is null || value.Reference == _settings.Ai.DefaultModel)
            {
                return;
            }
            var next = _settings.Ai with { DefaultModel = value.Reference };
            if (Commit(next))
            {
                _selectedDefault = value;
                ShowDefaultHint = false;
            }
            OnPropertyChanged();
        }
    }

    public Func<object?, string?> DefaultTextSelector => static item => (item as AiDefaultOption)?.Label;
    public bool SaveHistory => _settings.Ai.SaveHistory;
    internal MainViewModel Main { get; }

    internal void Open(AiServiceProfile? service)
    {
        Service.CancelRequests();
        Service = new AiSettingsEditor(service);
        EditingConnection = service is null;
        Editing = true;
        ShowDefaultHint = false;
        Error = null;
    }

    internal void EditConnection() => EditingConnection = true;

    internal void ShowModels()
    {
        Service.CancelRequests();
        if (Service.Model.HasValue())
        {
            Service.AddModelCommand.Execute(null);
        }
        Service.SetStatus(null);
        EditingConnection = false;
    }

    internal void Close()
    {
        Service.CancelRequests();
        Editing = false;
        EditingConnection = false;
    }

    internal void Refresh()
    {
        _refreshing = true;
        try
        {
            var catalog = _settings.Ai;
            Services = [.. catalog.Services.Select(profile => new AiServiceRow(profile, GetStatus(profile)))];
            var options = new List<AiDefaultOption> { new(null, AppLangResources.Get(AppLangResourceKind.CatalogNoDefault)) };
            foreach (var service in catalog.Services.Where(s => s.Enabled))
            {
                var configured = service.Configured;
                foreach (var model in service.Models.Where(m => m.Enabled))
                {
                    var reference = new AiModelRef(service.ServiceId, model.ModelId);
                    if (configured || reference == catalog.DefaultModel)
                    {
                        options.Add(new AiDefaultOption(reference, $"{service.Name} · {model.DisplayName}"));
                    }
                }
            }
            Defaults = [.. options];
            _selectedDefault = Defaults.Single(o => o.Reference == catalog.DefaultModel);
            OnPropertyChanged(nameof(SelectedDefault));
            OnPropertyChanged(nameof(SaveHistory));
            Service.RefreshLanguage();
        }
        finally
        {
            _refreshing = false;
        }
    }

    internal bool SetHistory(bool enabled)
    {
        var saved = Commit(_settings.Ai with { SaveHistory = enabled });
        OnPropertyChanged(nameof(SaveHistory));
        return saved;
    }

    internal AiCatalog? Prepare(bool remove = false)
    {
        var current = _settings.Ai;
        var services = new List<AiServiceProfile>(current.Services);
        var index = services.FindIndex(profile => profile.ServiceId == Service.ServiceId);
        if (remove)
        {
            services.RemoveAt(index);
        }
        else
        {
            if (Service.Build() is not { } service)
            {
                return null;
            }
            if (services.Exists(s => s.ServiceId != service.ServiceId && s.Name.EqualsIgnoreCase(service.Name)))
            {
                Service.SetStatus(AppLangResourceKind.CatalogDuplicateName);
                return null;
            }
            if (index == -1)
            {
                services.Add(service);
            }
            else
            {
                services[index] = service;
            }
        }
        var defaultModel = Service.Directory.Default;
        if (defaultModel is { } selected && !services.Exists(s => s.Enabled && s.ServiceId == selected.ServiceId && s.Models.Exists(m => m.Enabled && m.ModelId == selected.ModelId)))
        {
            Service.SetStatus(AppLangResourceKind.CatalogChangeDefaultFirst);
            return null;
        }
        var next = current with { Services = services, DefaultModel = defaultModel };
        if (Main.Conversations.HasBusyRemoval(next))
        {
            Service.SetStatus(AppLangResourceKind.CatalogBusyRemoval);
            return null;
        }
        return next;
    }

    internal void Apply(AiCatalog next, int confirmedCount)
    {
        if (Main.Conversations.HasBusyRemoval(next) || Main.Conversations.CountAffected(next) > confirmedCount)
        {
            Service.SetStatus(AppLangResourceKind.CatalogBusyRemoval);
            return;
        }
        var first = Defaults.Length == 1;
        if (Commit(next))
        {
            Close();
            Refresh();
            ShowDefaultHint = first && Defaults.Length > 1 && next.DefaultModel is null;
        }
    }

    private static string GetStatus(AiServiceProfile service)
    {
        if (!service.Enabled)
        {
            return AppLangResources.Get(AppLangResourceKind.CatalogDisabled);
        }
        if (!service.Configured)
        {
            return AppLangResources.Get(AppLangResourceKind.CatalogIncomplete);
        }
        return AppLangResources.Format(AppLangResourceKind.CatalogCount, service.Models.Count(m => m.Enabled));
    }

    private bool Commit(AiCatalog next)
    {
        var previous = _settings.Ai;
        try
        {
            _settings.SaveCatalog(next);
        }
        catch (Exception ex)
        {
            _sessionManager.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceSettings), AppLangResources.Format(AppLangResourceKind.SaveAiFailedLog, ex.Message), LogLevel.Error);
            if (Editing)
            {
                Service.SetStatus(AppLangResourceKind.SaveAiFailed);
            }
            else
            {
                Error = AppLangResources.Get(AppLangResourceKind.SaveAiFailed);
            }
            return false;
        }
        Error = null;
        Main.Conversations.ApplyCatalog(previous);
        return true;
    }
}
