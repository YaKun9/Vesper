using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _error = string.Empty;

    public bool HasError => Error.Length > 0;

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
            Error = "请填写主机地址、用户名和 1 到 65535 之间的端口。";
            _main.SessionManager.AppendLog("Hosts", $"未保存：{Error}", LogLevel.Error);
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
            Error = "保存主机配置或加密凭据失败，请查看运维日志。";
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

        Error = "删除主机失败，请查看运维日志。";
        return false;
    }
}
