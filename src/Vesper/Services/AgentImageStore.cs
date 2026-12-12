using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

/// <summary>草稿和聊天历史共享内容。每个会话按唯一图片计费，进程内跨会话也只保留一份规范化数据。</summary>
internal sealed class AgentImageStore
{
    private const int SessionBytes = 24 * 1024 * 1024;
    private const int ProcessBytes = 64 * 1024 * 1024;
    private static readonly Lock _gate = new();
    private static readonly Dictionary<string, Entry> _pool = [];
    private static int _total;
    private readonly Dictionary<Entry, int> _references = [];
    private int _used;

    internal AgentImageContent Retain(AgentImageContent content)
    {
        lock (_gate)
        {
            var size = content.Bytes.Length;
            _pool.TryGetValue(content.Digest, out var entry);
            if (entry is not null && _references.TryGetValue(entry, out var count))
            {
                _references[entry] = count + 1;
                return entry.Content;
            }
            if (size > SessionBytes - _used)
            {
                throw new ImageImportException(AppLangResourceKind.ImageSessionLimit);
            }
            if (entry is null)
            {
                if (size > ProcessBytes - _total)
                {
                    throw new ImageImportException(AppLangResourceKind.ImageProcessLimit);
                }
                entry = new Entry(content);
                _pool.Add(content.Digest, entry);
                _total += size;
            }
            _references.Add(entry, 1);
            _used += size;
            entry.Sessions++;
            return entry.Content;
        }
    }

    internal void Release(AgentImageContent content)
    {
        lock (_gate)
        {
            var entry = _pool[content.Digest];
            var count = _references[entry];
            if (count > 1)
            {
                _references[entry] = count - 1;
                return;
            }
            _references.Remove(entry);
            _used -= entry.Content.Bytes.Length;
            ReleaseSession(entry);
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            foreach (var entry in _references.Keys)
            {
                ReleaseSession(entry);
            }
            _references.Clear();
            _used = 0;
        }
    }

    private static void ReleaseSession(Entry entry)
    {
        if (--entry.Sessions == 0)
        {
            _pool.Remove(entry.Content.Digest);
            _total -= entry.Content.Bytes.Length;
        }
    }

    private sealed class Entry(AgentImageContent content)
    {
        internal AgentImageContent Content { get; } = content;
        internal int Sessions { get; set; }
    }
}
