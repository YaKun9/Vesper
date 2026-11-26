using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.ViewModels;

public sealed partial class HostEditorViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly HostProfile? _original;

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private string _tag;

    [ObservableProperty]
    private string _host;

    [ObservableProperty]
    private string _port;

    [ObservableProperty]
    private string _username;

    [ObservableProperty]
    private string _password;

    [ObservableProperty]
    private string _privateKeyPath;

    private AppLangResourceKind? _errorKind;

    public string Error => _errorKind is { } kind ? AppLangResources.Get(kind) : string.Empty;
    public bool HasError => _errorKind is not null;

    public bool CanDelete => _original is not null;

    internal HostEditorViewModel(MainViewModel main, HostProfile? original, HostProfile draft)
    {
        _main = main;
        _original = original;
        _name = draft.Name;
        _tag = draft.Tag;
        _host = draft.Host;
        _port = draft.Port.ToString(CultureInfo.CurrentCulture);
        _username = draft.Username;
        _password = draft.Password;
        _privateKeyPath = draft.PrivateKeyPath;
    }

    internal HostProfile? Save()
    {
        if (!int.TryParse(Port, out var port) || port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(Username))
        {
            SetError(AppLangResourceKind.InvalidHostDetails);
            _main.SessionManager.AppendLog(
                AppLangResources.Get(AppLangResourceKind.LogSourceHosts),
                AppLangResources.Format(AppLangResourceKind.HostNotSaved, Error),
                LogLevel.Error);
            return null;
        }

        var host = _original?.Clone() ?? new HostProfile();
        host.Name = string.IsNullOrWhiteSpace(Name) ? Host.Trim() : Name.Trim();
        host.Tag = string.IsNullOrWhiteSpace(Tag) ? "SSH" : Tag.Trim();
        host.Host = Host.Trim();
        host.Port = port;
        host.Username = Username.Trim();
        host.Password = Password;
        host.PrivateKeyPath = PrivateKeyPath.Trim();

        if (!_main.SaveHost(_original, host))
        {
            SetError(AppLangResourceKind.SaveHostFailed);
            return null;
        }

        return host;
    }

    internal bool Delete()
    {
        if (_main.DeleteHost(_original!))
        {
            return true;
        }

        SetError(AppLangResourceKind.DeleteHostFailed);
        return false;
    }

    internal void RefreshLanguage() => OnPropertyChanged(nameof(Error));

    private void SetError(AppLangResourceKind kind)
    {
        _errorKind = kind;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }
}
