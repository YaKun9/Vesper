using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using TKCode.Arc.Localization;
using Vesper.Models;

namespace Vesper.Services;

/// <summary>客户端只按服务修订与实际模型共享。正在执行或等待审批的回合不计入空闲上限。</summary>
internal sealed class AiClientPool
{
    private const int MaxIdle = 4;
    private readonly Lock _gate = new();
    private readonly Dictionary<(AiModelRef Model, long Revision), Entry> _clients = [];
    private readonly LinkedList<Entry> _idle = [];
    private bool _closed;

    internal AiClientLease Rent(AiSettings settings)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            var key = (settings.Reference, settings.Revision);
            if (!_clients.TryGetValue(key, out var entry))
            {
                entry = new Entry(key, AiModelService.CreateClient(settings));
                _clients.Add(key, entry);
            }
            else if (entry.References == 0)
            {
                _idle.Remove(entry.Node);
            }
            entry.References++;
            return new AiClientLease(this, entry);
        }
    }

    internal void Retire(Func<AiModelRef, long, bool> keep)
    {
        lock (_gate)
        {
            foreach (var (key, entry) in _clients)
            {
                if (!keep(key.Model, key.Revision))
                {
                    _clients.Remove(key);
                    entry.Retired = true;
                    if (entry.References == 0)
                    {
                        _idle.Remove(entry.Node);
                        entry.Client.Dispose();
                    }
                }
            }
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            Retire(static (_, _) => false);
        }
    }

    internal void Release(Entry entry)
    {
        lock (_gate)
        {
            if (--entry.References != 0)
            {
                return;
            }
            if (entry.Retired)
            {
                entry.Client.Dispose();
                return;
            }
            _idle.AddLast(entry.Node);
            if (_idle.Count > MaxIdle)
            {
                var oldest = _idle.First!.Value;
                _idle.RemoveFirst();
                _clients.Remove(oldest.Key);
                oldest.Client.Dispose();
            }
        }
    }

    internal sealed class Entry
    {
        private readonly Dictionary<(LanguageTag Language, AgentAccessMode? Mode), ChatClientAgent> _agents = [];

        internal Entry((AiModelRef Model, long Revision) key, IChatClient client)
        {
            Key = key;
            Client = client;
            Node = new LinkedListNode<Entry>(this);
        }

        internal (AiModelRef Model, long Revision) Key { get; }
        internal IChatClient Client { get; }
        internal LinkedListNode<Entry> Node { get; }
        internal int References { get; set; }
        internal bool Retired { get; set; }

        // 只在 UI 线程选择工具和回复语言。null 表示没有终端或者模型不支持工具。
        internal ChatClientAgent GetAgent(AgentAccessMode? mode, Func<IChatClient, AgentAccessMode?, ChatClientAgent> create)
        {
            var key = (ArcLanguage.Current, mode);
            if (!_agents.TryGetValue(key, out var agent))
            {
                agent = create(Client, mode);
                _agents.Add(key, agent);
            }
            return agent;
        }
    }
}

/// <summary>整组审批转移同一份租约，撤销或完成时归还一次。</summary>
internal sealed class AiClientLease(AiClientPool pool, AiClientPool.Entry entry) : IDisposable
{
    private AiClientPool? _owner = pool;

    internal IChatClient Client => entry.Client;

    public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(entry);

    internal bool Matches(AiSettings settings) => !entry.Retired && entry.Key == (settings.Reference, settings.Revision);

    internal ChatClientAgent GetAgent(AgentAccessMode? mode, Func<IChatClient, AgentAccessMode?, ChatClientAgent> create) => entry.GetAgent(mode, create);
}
