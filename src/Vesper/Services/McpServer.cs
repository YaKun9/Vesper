using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>服务状态属于当前连接实例。迟到通知只能撤销产生它的那次连接。</summary>
public sealed class McpServer : ObservableObject
{
    private readonly McpRegistry _registry;
    private CancellationTokenSource? _opening;
    private Task<McpDefinition[]>? _loading;
    private Task _closing = Task.CompletedTask;
    private AppLangResourceKind _state;
    private AppLangResourceKind? _error;

    internal McpServer(McpRegistry registry, McpProfile profile)
    {
        _registry = registry;
        Profile = profile;
        _state = profile.Enabled ? McpOffline : McpDisabled;
    }

    public Guid Id => Profile.Id;
    public string Name => Profile.Name;
    public string Status => AppLangResources.Get(_state);
    public string Error => _error.HasValue ? AppLangResources.Get(_error.Value) : string.Empty;
    public bool Enabled => Profile.Enabled;
    public bool CanConnect => Enabled && Connection is null;
    public bool CanDisconnect => Connection is not null;
    public bool CanRefresh => Connection is not null && _state != McpConnecting;
    public bool Online => _state == McpOnline;
    public string Destination => Profile.Transport == McpTransportKind.Stdio ? Profile.Program : Profile.Endpoint;
    internal McpProfile Profile { get; }
    internal McpConnection? Connection { get; private set; }
    internal McpDefinition[] Tools { get; private set; } = [];

    internal Task ConnectAsync(CancellationToken ct)
    {
        if (!CanConnect || !_registry.Servers.Contains(this))
        {
            throw new InvalidOperationException(AppLangResources.Get(McpStaleTool));
        }
        Connection = new McpConnection(Profile, OnInvalidated);
        return LoadAsync(Connection, connect: true, ct);
    }

    internal Task RefreshAsync(CancellationToken ct)
    {
        if (!CanRefresh)
        {
            throw new InvalidOperationException(AppLangResources.Get(McpStaleTool));
        }
        _registry.Invalidate(Id, forget: false);
        return LoadAsync(Connection!, connect: false, ct);
    }

    internal Task DisconnectAsync(bool forget = false)
    {
        var active = Connection;
        Connection = null;
        Tools = [];
        active?.Revoke();
        _registry.Invalidate(Id, forget);
        var loading = _loading;
        _loading = null;
        _ = _opening?.CancelAsync();
        _opening = null;
        SetState(Enabled ? McpOffline : McpDisabled);
        if (active is not null)
        {
            var release = ReleaseAsync(active, loading);
            _closing = _closing.IsCompletedSuccessfully ? release : Task.WhenAll(_closing, release);
        }
        return _closing;
    }

    private static async Task ReleaseAsync(McpConnection active, Task<McpDefinition[]>? loading)
    {
        if (loading is not null)
        {
            // 加载异常由 LoadAsync 统一展示。退出等待只负责回收已取得的连接资源。
            await ((Task)loading).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        await active.DisposeAsync().ConfigureAwait(false);
    }

    private async Task LoadAsync(McpConnection connection, bool connect, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        _opening = timeout;
        Tools = [];
        SetState(McpConnecting);
        try
        {
            _loading = Task.Run(() => connect ? connection.OpenAsync(timeout.Token) : connection.ListAsync(timeout.Token), timeout.Token);
            var definitions = await _loading;
            timeout.Token.ThrowIfCancellationRequested();
            if (Connection == connection && connection.Active)
            {
                Tools = definitions;
                SetState(McpOnline, connection.SkippedSchemas ? McpSkippedSchemas : null);
            }
        }
        catch (Exception ex)
        {
            if (Connection == connection)
            {
                var key = ex switch
                {
                    OperationCanceledException => McpTimeout,
                    InvalidDataException when ex.Message == AppLangResources.Get(McpProtocolError) => McpProtocolError,
                    InvalidDataException when ex.Message == AppLangResources.Get(McpInvalidProgram) => McpInvalidProgram,
                    InvalidDataException => McpInvalidCatalog,
                    _ => McpConnectFailed,
                };
                var release = DisconnectAsync();
                if (!ct.IsCancellationRequested)
                {
                    SetState(McpFailed, key);
                }
                await release;
            }
        }
        finally
        {
            if (_opening == timeout)
            {
                _opening = null;
                _loading = null;
            }
        }
    }

    private void OnInvalidated(McpConnection connection, bool changed)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Connection != connection || (changed && connection.Active))
            {
                return;
            }
            if (changed)
            {
                _registry.Invalidate(Id, forget: false);
                Tools = [];
                SetState(McpOnline, McpCatalogChanged);
            }
            else
            {
                _ = DisconnectAsync();
                SetState(McpFailed, McpConnectFailed);
            }
        });
    }

    private void SetState(AppLangResourceKind state, AppLangResourceKind? error = null)
    {
        _state = state;
        _error = error;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(Online));
        OnPropertyChanged(nameof(Tools));
    }
}
