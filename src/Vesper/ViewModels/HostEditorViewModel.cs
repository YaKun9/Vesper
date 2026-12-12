using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
        Group = draft.Group;
        GroupNames = [.. main.HostList.Groups.Where(group => group.Name.HasValue()).Select(group => group.Name!)];
        Host = draft.Host;
        Port = draft.Port.ToString(CultureInfo.CurrentCulture);
        Username = draft.Username;
        AutoReconnect = draft.AutoReconnect;
        Password = draft.Password;
        PrivateKeyPath = draft.PrivateKeyPath;
        PrivateKeyPassphrase = draft.PrivateKeyPassphrase;
        LegacyCredential = draft.LegacyCredential;
    }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial string Tag { get; set; }

    [ObservableProperty]
    public partial string Group { get; set; }

    public IReadOnlyList<string> GroupNames { get; }

    [ObservableProperty]
    public partial string Host { get; set; }

    [ObservableProperty]
    public partial string Port { get; set; }

    [ObservableProperty]
    public partial string Username { get; set; }

    [ObservableProperty]
    public partial bool AutoReconnect { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrivateKeyPath))]
    public partial string PrivateKeyPath { get; set; }

    [ObservableProperty]
    public partial string PrivateKeyPassphrase { get; set; }

    public bool HasPrivateKeyPath => PrivateKeyPath.HasValue();

    public bool NeedsCredentialChoice => LegacyCredential.IsNotEmpty();

    public string PrivateKeyPickerError => PrivateKeyPickerErrorKind is { } kind ? AppLangResources.Get(kind) : string.Empty;

    public string Error => _errorKind is { } kind ? AppLangResources.Get(kind) : string.Empty;
    public bool HasError => _errorKind is not null;

    public bool CanDelete => _original is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrivateKeyPickerError))]
    internal partial AppLangResourceKind? PrivateKeyPickerErrorKind { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsCredentialChoice))]
    internal partial string LegacyCredential { get; set; }

    internal HostProfile? Save()
    {
        if (NeedsCredentialChoice)
        {
            return null;
        }

        if (!int.TryParse(Port, out var port) || port is < 1 or > 65535 || Host.IsBlank() || Username.IsBlank())
        {
            SetError(AppLangResourceKind.InvalidHostDetails);
            _main.SessionManager.AppendLog(AppLangResources.Get(AppLangResourceKind.LogSourceHosts), AppLangResources.Format(AppLangResourceKind.HostNotSaved, Error), LogLevel.Error);
            return null;
        }

        var host = _original?.Clone() ?? new HostProfile();
        host.Name = Name.OrDefault(Host.Trim());
        host.Tag = Tag.OrDefault("SSH");
        host.Group = Group;
        host.Host = Host.Trim();
        host.Port = port;
        host.Username = Username.Trim();
        host.AutoReconnect = AutoReconnect;
        host.Password = Password;
        host.PrivateKeyPath = PrivateKeyPath.Trim();
        host.PrivateKeyPassphrase = host.PrivateKeyPath.HasValue() ? PrivateKeyPassphrase : string.Empty;
        host.LegacyCredential = string.Empty;

        // 复用原配置对象，避免直接连接时发布新的凭据修订或让列表持有不同的实例。
        if (_original is not null && _original.HasSameConfiguration(host))
        {
            return _original;
        }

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

    [RelayCommand]
    private void UseLegacyPassphrase()
    {
        PrivateKeyPassphrase = LegacyCredential;
        LegacyCredential = string.Empty;
    }

    [RelayCommand]
    private void UseLegacyPassword()
    {
        Password = LegacyCredential;
        LegacyCredential = string.Empty;
    }

    private void SetError(AppLangResourceKind kind)
    {
        _errorKind = kind;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }
}
