using System.Collections.ObjectModel;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>只在打开管理界面时读取配置。服务连接逐个由用户确认，对话只能选择已连接的工具。</summary>
internal sealed class McpRegistry(string? directory = null)
{
    private readonly McpSettingsStore _store = new(directory);
    private Guid _revision;
    private bool _closed;

    internal event Action<Guid, bool>? Revoked;

    internal ObservableCollection<McpServer> Servers { get; } = [];

    internal async Task OpenAsync()
    {
        var previous = _revision;
        var snapshot = await Task.Run(_store.Read);
        if (_closed || snapshot.Revision == _revision || previous != _revision)
        {
            return;
        }

        await PublishAsync(snapshot);
    }

    internal async Task SaveAsync(McpProfile profile)
    {
        profile.Validate(checkFiles: false);
        if (Servers.Any(s => s.Id != profile.Id && s.Name.EqualsIgnoreCase(profile.Name)))
        {
            throw new InvalidDataException(AppLangResources.Get(McpInvalidName));
        }
        // 编辑和凭据替换均产生新修订。旧目录不能按工具名称重绑。
        var next = profile with { Revision = Guid.NewGuid() };
        var profiles = Servers.Select(s => s.Profile).ToList();
        var index = profiles.FindIndex(p => p.Id == profile.Id);
        if (index < 0)
        {
            profiles.Add(next);
        }
        else
        {
            profiles[index] = next;
        }
        await CommitAsync([.. profiles]);
    }

    internal Task DeleteAsync(McpServer server) => CommitAsync([.. Servers.Where(item => item != server).Select(item => item.Profile)]);

    internal Task CloseAsync()
    {
        _closed = true;
        return Task.WhenAll(Servers.Select(server => server.DisconnectAsync()));
    }

    internal void Invalidate(Guid id, bool forget)
    {
        if (!_closed)
        {
            Revoked?.Invoke(id, forget);
        }
    }

    private async Task CommitAsync(McpProfile[] profiles)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var expected = _revision;
        var next = new McpConfiguration(Guid.NewGuid(), profiles);
        await Task.Run(() => _store.Commit(expected, next));
        if (!_closed)
        {
            await PublishAsync(next);
        }
    }

    private Task PublishAsync(McpConfiguration snapshot)
    {
        _revision = snapshot.Revision;
        List<Task> closing = [];
        foreach (var server in Servers.ToArray())
        {
            if (snapshot.Servers.All(profile => profile.Revision != server.Profile.Revision || profile.Id != server.Id))
            {
                closing.Add(server.DisconnectAsync(forget: true));
                Servers.Remove(server);
            }
        }
        for (var i = 0; i < snapshot.Servers.Length; i++)
        {
            var profile = snapshot.Servers[i];
            if (Servers.All(server => server.Id != profile.Id))
            {
                Servers.Insert(i, new McpServer(this, profile));
            }
        }
        return Task.WhenAll(closing);
    }
}
