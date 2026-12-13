using System.Diagnostics;
using Vesper.Localization;
using Vesper.Utilities;

namespace Vesper.Services;

/// <summary>加密索引和不可变分段。所有窗口共享一次索引提交，不同对话可并行生成分段。</summary>
internal sealed class ConversationHistoryStore
{
    private const int PageSize = 50;
    private readonly string _directory;
    private readonly string _keyPath;
    private readonly string _stagingLock;

    internal ConversationHistoryStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(AppPaths.LocalDataDirectory, "conversations");
        _keyPath = Path.Combine(_directory, ".history.key");
        _stagingLock = Path.Combine(_directory, "staging.lock");
        IndexPath = Path.Combine(_directory, "index.bin");
    }

    internal string IndexPath { get; }

    internal ConversationHistory Create(Guid id) => new(this, id, null);

    internal Task<ConversationHistory[]> OpenAsync() => Task.Run(Open);

    internal HistoryEntry[] Read(ConversationHistory history, int endExclusive, int limit)
    {
        // 取锁后才读取版本。等待期间同一对话可能已追加消息、换掉原来的尾页，或被清空、删除。
        using var writer = AcquireWriter();
        if (history.Current is not { } version || version.Count < endExclusive)
        {
            throw new OperationCanceledException();
        }
        using var cipher = new HistoryCipher(_keyPath);
        var start = Math.Max(0, endExclusive - limit);
        var result = new HistoryEntry[endExclusive - start];
        for (var offset = start; offset < endExclusive;)
        {
            var page = ReadPage(cipher, version, offset / PageSize);
            var length = Math.Min(endExclusive - offset, page.Length - (offset % PageSize));
            page.AsSpan(offset % PageSize, length).CopyTo(result.AsSpan(offset - start));
            offset += length;
        }
        return result;
    }

    internal void Commit(Guid id, HistoryVersion? expected, HistorySummary? summary, HistoryEntry[]? entries, bool reset, Action<string, HistoryVersion?> publish)
    {
        // 首次启用历史才创建目录。分段可在索引锁外生成，共享锁只阻止另一实例将它们误认为崩溃遗留。
        Directory.CreateDirectory(_directory);
        using var staging = BeginWrite();
        using var cipher = new HistoryCipher(_keyPath);
        var added = new List<Guid>();
        var temporary = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            var previous = reset ? null : expected;
            var next = summary is null ? null : Append(cipher, previous, summary, entries, added);
            using var writer = AcquireWriter();
            // 重新加载最新索引，只合并自己持有的修订，其他会话的增删保持原样。
            using var current = new HistoryCipher(_keyPath);
            var index = ReadIndex(current);
            if (index.GetValueOrDefault(id)?.Revision != expected?.Revision)
            {
                throw new IOException(AppLangResources.Get(AppLangResourceKind.HistoryRevisionConflict));
            }
            if (next is null)
            {
                index.Remove(id);
            }
            else
            {
                index[id] = next;
            }

            current.Write(temporary, Guid.Empty, index, HistoryJsonContext.Default.Index);
            publish(temporary, next);
            added.Clear();
            if (expected is not null)
            {
                foreach (var page in expected.Pages.Except(next?.Pages ?? []))
                {
                    Remove(PagePath(page));
                }
            }
        }
        finally
        {
            Remove(temporary);
            foreach (var page in added)
            {
                Remove(PagePath(page));
            }
        }
    }

    private static Dictionary<Guid, HistoryVersion> Validate(Dictionary<Guid, HistoryVersion> index)
    {
        foreach (var (id, version) in index)
        {
            if (version is null || id != version.Summary.Id || version.Count < 0 || version.Pages.Length != (version.Count + (PageSize - 1L)) / PageSize || !Enum.IsDefined(version.Summary.State))
            {
                throw HistoryCipher.InvalidHistory();
            }
        }
        // 首版单目标记录只在读取索引的边界升级。重启不会重建连接或授权。
        foreach (var (id, version) in index.Where(pair => pair.Value.Summary.HostId is not null).ToArray())
        {
            var summary = version.Summary;
            index[id] = version with
            {
                Summary = summary with
                {
                    Targets = [new SavedTarget(summary.HostId!, string.Empty)],
                    HostId = null,
                },
            };
        }
        return index;
    }

    private static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 已提交的索引为准。下次打开再回收被占用的旧分段，不在诊断日志中记录文件名。
            Trace.TraceWarning(AppLangResources.Get(AppLangResourceKind.HistoryCleanupWarning));
        }
    }

    private ConversationHistory[] Open()
    {
        FileStream writer;
        try
        {
            writer = AcquireWriter();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        using (writer)
        {
            if (!HasIndex())
            {
                return [];
            }
            using var cipher = new HistoryCipher(_keyPath);
            var index = ReadIndex(cipher);
            Recover(index);
            return [.. index.Select(pair => new ConversationHistory(this, pair.Key, pair.Value))];
        }
    }

    private FileStream BeginWrite()
    {
        using var writer = AcquireWriter();
        if (!HasIndex())
        {
            // 初始化后索引必须始终存在。若只有新建密钥且无任何已提交分段，可安全完成首次初始化。
            using var cipher = new HistoryCipher(_keyPath, create: !File.Exists(_keyPath));
            var temporary = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                cipher.Write(temporary, Guid.Empty, [], HistoryJsonContext.Default.Index);
                File.Move(temporary, IndexPath);
            }
            finally
            {
                Remove(temporary);
            }
        }
        return new FileStream(_stagingLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
    }

    private bool HasIndex()
    {
        if (File.Exists(IndexPath))
        {
            return true;
        }
        if (File.Exists(_stagingLock) || Directory.EnumerateFiles(_directory, "*.page").Any())
        {
            throw HistoryCipher.InvalidHistory();
        }
        return false;
    }

    private Dictionary<Guid, HistoryVersion> ReadIndex(HistoryCipher cipher) => Validate(cipher.Read(IndexPath, Guid.Empty, HistoryJsonContext.Default.Index));

    private HistoryVersion Append(HistoryCipher cipher, HistoryVersion? previous, HistorySummary summary, HistoryEntry[]? entries, List<Guid> added)
    {
        var safe = summary with { Title = SensitiveDataRedactor.Redact(summary.Title) };
        var count = previous?.Count ?? 0;
        var revision = Guid.NewGuid();
        if (entries is null or { Length: 0 })
        {
            return new HistoryVersion(safe, revision, count, previous?.Pages ?? []);
        }

        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            entries[i] = entry with { Text = SensitiveDataRedactor.Redact(entry.Text) };
        }

        // 旧整页不重写，最多解密一个未满的尾页。追加期间旧索引仍指向完整、可读的版本。
        var total = checked(count + entries.Length);
        var pages = new List<Guid>();
        if (previous is not null)
        {
            pages.AddRange(previous.Pages);
            if (count % PageSize != 0)
            {
                var last = pages.Count - 1;
                entries = [.. ReadPage(cipher, previous, last), .. entries];
                pages.RemoveAt(last);
            }
        }

        foreach (var chunk in entries.Chunk(PageSize))
        {
            var page = Guid.NewGuid();
            added.Add(page);
            cipher.Write(PagePath(page), page, chunk, HistoryJsonContext.Default.HistoryEntryArray);
            pages.Add(page);
        }
        return new HistoryVersion(safe, revision, total, [.. pages]);
    }

    private HistoryEntry[] ReadPage(HistoryCipher cipher, HistoryVersion version, int number)
    {
        var id = version.Pages[number];
        var page = cipher.Read(PagePath(id), id, HistoryJsonContext.Default.HistoryEntryArray);
        if (page.Length != Math.Min(PageSize, version.Count - (number * PageSize)) || page.Any(e => e is null || !Enum.IsDefined(e.Role)))
        {
            throw HistoryCipher.InvalidHistory();
        }
        return page;
    }

    private string PagePath(Guid page) => Path.Combine(_directory, $"{page:N}.page");

    private void Recover(Dictionary<Guid, HistoryVersion> index)
    {
        FileStream exclusive;
        try
        {
            exclusive = new FileStream(_stagingLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e) when ((e.HResult & 0xffff) is 11 or 32 or 35)
        {
            // 仍有会话准备提交，分段可能尚未进入索引，留待下次打开。
            return;
        }
        using (exclusive)
        {
            var committed = index.Values.SelectMany(version => version.Pages).ToHashSet();
            foreach (var path in Directory.EnumerateFiles(_directory))
            {
                if (Path.GetExtension(path) is ".page" or ".tmp" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var page) && !committed.Contains(page))
                {
                    Remove(path);
                }
            }
        }
    }

    private FileStream AcquireWriter()
    {
        // 与 KnownHostsStore 一致，只等待系统报告的锁竞争。所有等待均发生在后台线程。
        while (true)
        {
            try
            {
                return new FileStream(IndexPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            }
            catch (IOException e) when ((e.HResult & 0xffff) is 11 or 32 or 35)
            {
                Thread.Sleep(20);
            }
        }
    }
}
