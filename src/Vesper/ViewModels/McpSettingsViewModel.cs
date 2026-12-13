using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Services;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.ViewModels;

public sealed class McpVariable
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public bool Secret { get; set; } = true;
}

public sealed partial class McpEditor : ObservableObject
{
    private readonly Guid _id;

    internal McpEditor(McpProfile? profile)
    {
        _id = profile?.Id ?? Guid.NewGuid();
        if (profile is null)
        {
            return;
        }
        Name = profile.Name;
        Transport = profile.Transport;
        Enabled = profile.Enabled;
        Endpoint = profile.Endpoint;
        Token = profile.Token;
        Program = profile.Program;
        WorkingDirectory = profile.WorkingDirectory;
        Arguments = string.Join('\n', profile.Arguments);
        foreach (var (name, value) in profile.Variables)
        {
            Variables.Add(new McpVariable { Name = name, Value = value, Secret = !profile.PublicVariables.Contains(name) });
        }
    }

    public string Name { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string Program { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public ObservableCollection<McpVariable> Variables { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Local))]
    public partial McpTransportKind Transport { get; set; }
    public bool Local => Transport == McpTransportKind.Stdio;

    internal bool Edits(McpServer server) => _id == server.Id;

    internal McpProfile Build()
    {
        var profile = new McpProfile
        {
            Id = _id,
            Revision = Guid.NewGuid(),
            Name = Name.Trim(),
            Transport = Transport,
            Enabled = Enabled,
        };
        if (!Local)
        {
            return profile with { Endpoint = Endpoint.Trim(), Token = Token.Trim() };
        }
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var variable in Variables)
        {
            if (!variables.TryAdd(variable.Name.Trim(), variable.Value))
            {
                throw new InvalidDataException(AppLangResources.Get(McpInvalidEnvironment));
            }
        }
        return profile with
        {
            Program = Program.Trim(),
            WorkingDirectory = WorkingDirectory.Trim(),
            Arguments = Arguments.IsEmpty() ? [] : Arguments.ReplaceLineEndings("\n").Split('\n'),
            Variables = variables,
            PublicVariables = [.. Variables.Where(variable => !variable.Secret).Select(variable => variable.Name.Trim())],
        };
    }
}

public sealed partial class McpToolChoice : ObservableObject
{
    private readonly McpServer _server;
    private readonly McpSelection? _selection;
    private readonly McpDefinition _definition;
    private bool _allowed;
    private bool _diagnostics;

    internal McpToolChoice(McpServer server, McpSelection? selection, McpDefinition definition)
    {
        _server = server;
        _definition = definition;
        _selection = selection;
        var active = selection?.Capture().FirstOrDefault(tool => tool.Reference.Fingerprint == definition.Reference.Fingerprint && tool.Reference.ServiceId == server.Id);
        var saved = selection?.References.FirstOrDefault(item => item.ServiceId == server.Id && item.Fingerprint == definition.Reference.Fingerprint);
        _allowed = active is not null;
        _diagnostics = active?.AllowInDiagnostics == true;
        Remembered = saved is not null;
    }

    public string Name => _definition.ToolName;
    public string Description => _definition.Description;
    public string Schema => _definition.Schema.GetRawText();
    public bool CanSelect => _selection is not null;
    public bool CanChangeAllowed => Allowed || _selection?.Owner.CanChangeModel == true;
    public bool CanChangeDiagnostics => Diagnostics || _selection?.Owner.CanChangeModel == true;
    public bool Remembered { get; }
    public bool Allowed
    {
        get => _allowed;
        set
        {
            if (_allowed == value)
            {
                return;
            }
            if (_selection is not null && _selection.Set(_server, _definition, value, diagnostics: false))
            {
                _allowed = value;
                _diagnostics = false;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Diagnostics));
                RefreshAccess();
            }
        }
    }

    public bool Diagnostics
    {
        get => Allowed && _diagnostics;
        set
        {
            if (_diagnostics == value)
            {
                return;
            }
            if (_selection is not null && Allowed && _selection.Set(_server, _definition, selected: true, diagnostics: value))
            {
                _diagnostics = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanChangeDiagnostics));
            }
        }
    }

    [ObservableProperty]
    public partial bool ShowSchema { get; set; }

    internal void RefreshAccess()
    {
        OnPropertyChanged(nameof(CanChangeAllowed));
        OnPropertyChanged(nameof(CanChangeDiagnostics));
    }
}

public sealed partial class McpSettingsViewModel : ObservableObject, IDisposable
{
    private readonly McpRegistry _registry;
    private readonly McpSelection? _selection;
    private bool _disposed;

    internal McpSettingsViewModel(McpRegistry registry, McpSelection? selection)
    {
        _registry = registry;
        _selection = selection;
        _selection?.Owner.PropertyChanged += OnOwnerChanged;
    }

    public ObservableCollection<McpServer> Servers => _registry.Servers;
    public string ToolHint
    {
        get
        {
            if (Tools.Length == 0)
            {
                return AppLangResources.Get(McpNoTools);
            }
            return AppLangResources.Get(_selection is null ? McpSelectHint : McpToolHint);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServer))]
    public partial McpServer? Selected { get; set; }
    public bool HasServer => Selected is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Editing))]
    public partial McpEditor? Editor { get; private set; }
    public bool Editing => Editor is not null;

    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolHint))]
    public partial McpToolChoice[] Tools { get; private set; } = [];

    [ObservableProperty]
    public partial bool Saving { get; private set; }

    public void Dispose()
    {
        _disposed = true;
        _selection?.Owner.PropertyChanged -= OnOwnerChanged;
        Selected?.PropertyChanged -= OnServerChanged;
    }

    internal async Task OpenAsync()
    {
        try
        {
            await _registry.OpenAsync();
            if (_disposed)
            {
                return;
            }
            Selected = Servers.FirstOrDefault();
            if (Selected is null)
            {
                Edit(null);
            }
        }
        catch (Exception)
        {
            Error = AppLangResources.Get(McpInvalidStorage);
        }
    }

    internal void Edit(McpServer? server)
    {
        Error = string.Empty;
        Editor = new McpEditor(server?.Profile);
    }

    internal void Cancel()
    {
        Error = string.Empty;
        Editor = null;
    }

    internal Task SaveAsync() => WriteAsync(() => Editor!.Build(), remove: null);

    internal Task ToggleAsync(McpServer server) => WriteAsync(() => server.Profile with { Enabled = !server.Enabled }, remove: null);

    internal Task DeleteAsync(McpServer server) => WriteAsync(null, server);

    partial void OnSelectedChanged(McpServer? oldValue, McpServer? newValue)
    {
        oldValue?.PropertyChanged -= OnServerChanged;
        newValue?.PropertyChanged += OnServerChanged;
        RefreshTools();
    }

    private async Task WriteAsync(Func<McpProfile>? build, McpServer? remove)
    {
        Saving = true;
        Error = string.Empty;
        try
        {
            if (remove is not null)
            {
                await _registry.DeleteAsync(remove);
                Selected = Servers.FirstOrDefault();
            }
            else
            {
                var profile = build!();
                await _registry.SaveAsync(profile);
                Selected = Servers.Single(server => server.Id == profile.Id);
            }
            Editor = null;
        }
        catch (InvalidDataException ex)
        {
            Error = ex.Message;
        }
        catch (Exception)
        {
            Error = AppLangResources.Get(McpStorageFailed);
        }
        finally
        {
            Saving = false;
        }
    }

    private void OnOwnerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentConversation.CanChangeModel))
        {
            foreach (var tool in Tools)
            {
                tool.RefreshAccess();
            }
        }
    }

    private void OnServerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(McpServer.Tools))
        {
            RefreshTools();
        }
    }

    private void RefreshTools()
    {
        Tools = Selected is { } server ? [.. server.Tools.Select(tool => new McpToolChoice(server, _selection, tool))] : [];
    }
}
