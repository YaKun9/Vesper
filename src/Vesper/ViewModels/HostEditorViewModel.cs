using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.ViewModels;

public sealed partial class HostEditorViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly HostProfile? _original;

    private AppLangResourceKind? _errorKind;

    internal HostEditorViewModel(MainViewModel main, HostProfile? original, HostProfile draft)
    {
        _main = main;
        _original = original;
        Name = draft.Name;
        Tag = draft.Tag;
        Host = draft.Host;
        Port = draft.Port.ToString(CultureInfo.CurrentCulture);
        Username = draft.Username;
        Password = draft.Password;
        PrivateKeyPath = draft.PrivateKeyPath;
    }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Tag { get; set; }

    [ObservableProperty]
    public partial string Host { get; set; }

    [ObservableProperty]
    public partial string Port { get; set; }

    [ObservableProperty]
    public partial string Username { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; }

    [ObservableProperty]
    public partial string PrivateKeyPath { get; set; }

    public string PrivateKeyPickerError => PrivateKeyPickerErrorKind is { } kind ? AppLangResources.Get(kind) : string.Empty;

    public string Error => _errorKind is { } kind ? AppLangResources.Get(kind) : string.Empty;
    public bool HasError => _errorKind is not null;

    public bool CanDelete => _original is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrivateKeyPickerError))]
    internal partial AppLangResourceKind? PrivateKeyPickerErrorKind { get; set; }

    internal HostProfile? Save()
    {
        if (!int.TryParse(Port, out var port) || port is < 1 or > 65535 || Host.IsBlank() || Username.IsBlank())
        {
            SetError(AppLangResourceKind.InvalidHostDetails);
            _main.SessionManager.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceHosts), AppLangResources.Format(AppLangResourceKind.HostNotSaved, Error), LogLevel.Error);
            return null;
        }

        var host = _original?.Clone() ?? new HostProfile();
        host.Name = Name.OrDefault(Host.Trim());
        host.Tag = Tag.OrDefault("SSH");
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

    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(PrivateKeyPickerError));
    }

    partial void OnPrivateKeyPathChanged(string value) => PrivateKeyPickerErrorKind = null;

    private void SetError(AppLangResourceKind kind)
    {
        _errorKind = kind;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }
}
