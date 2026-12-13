using System.Text.Json.Serialization;
using Vesper.Models;
using Vesper.Skills;

namespace Vesper.Services;

internal enum HistoryState
{
    Idle,
    Running,
    Prepared,
    Completed,
    Failed,
    Stopped,
}

// 索引仅记录可恢复的选择。Running 和 Prepared 供界面标为中断、待核实，不能据此重建执行上下文。
internal sealed record HistorySummary(Guid Id, string Title, DateTimeOffset UpdatedUtc, bool Archived, bool Pinned, Guid? ServiceId, string? ModelId, string? Reasoning, HistoryState State, bool Named = false, SavedTarget[]? Targets = null, SkillPreferences? Skills = null, McpToolRef[]? McpTools = null)
{
    // 只在升级首版单目标索引时读取。新索引省略此字段，不能将它列为必需的构造参数。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostId { get; init; }
}

// 只接收已完成的显示文字和独立的操作摘要，绝不序列化气泡、工具参数、审批对象、模型配置或附件。
internal sealed record HistoryEntry(Guid Id, DateTimeOffset CreatedUtc, AgentMessageRole Role, string Text, bool HasImages, string? HostId, Guid? ServiceId, string? ModelId);

internal sealed record HistoryVersion(HistorySummary Summary, Guid Revision, int Count, Guid[] Pages);

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Dictionary<Guid, HistoryVersion>), TypeInfoPropertyName = "Index")]
[JsonSerializable(typeof(HistoryEntry[]))]
internal sealed partial class HistoryJsonContext : JsonSerializerContext { }

/// <summary>单个对话的有序写入队列。仅在切换索引时发布可见版本，磁盘操作不占用界面线程。</summary>
internal sealed class ConversationHistory(ConversationHistoryStore store, Guid id, HistoryVersion? version)
{
    private readonly Lock _queueLock = new();
    private volatile HistoryVersion? _current = version;
    private Task _writing = Task.CompletedTask;
    private int _generation;
    private bool _deleted;

    internal Guid Id { get; } = id;
    internal HistoryVersion? Current => _current;
    internal HistorySummary? Snapshot => _current?.Summary;
    internal int Count => _current?.Count ?? 0;

    internal Task SaveAsync(HistorySummary summary, IReadOnlyList<HistoryEntry>? append = null) => Enqueue(summary, append?.ToArray(), reset: false);

    internal Task ClearAsync(HistorySummary summary) => Enqueue(summary, null, reset: true);

    internal Task DeleteAsync() => Enqueue(null, null, reset: true);

    internal Task FlushAsync()
    {
        lock (_queueLock)
        {
            return _writing;
        }
    }

    internal Task<HistoryEntry[]> ReadPageAsync(int endExclusive, int limit = 50)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(endExclusive);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(endExclusive, Count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (endExclusive == 0)
        {
            return Task.FromResult<HistoryEntry[]>([]);
        }

        return Task.Run(() => store.Read(this, endExclusive, limit));
    }

    private Task Enqueue(HistorySummary? summary, HistoryEntry[]? entries, bool reset)
    {
        lock (_queueLock)
        {
            // 取消中的回合可能仍在投递完成通知，交给调用方与其他取消一样异步观察。
            if (_deleted)
            {
                return Task.FromCanceled(new CancellationToken(canceled: true));
            }
            if (reset)
            {
                // 先阻止尚未发布的旧分段进入索引。删除失败允许用户重试，成功后此句柄永久失效。
                _generation++;
                _deleted = summary is null;
            }
            var generation = _generation;
            var previous = _writing;
            _writing = Task.Run(async () =>
            {
                try
                {
                    // 不丢弃排队时仍在写的错误。清空、删除可显式放弃整批尚未提交的内容。
                    await previous.ConfigureAwait(reset ? ConfigureAwaitOptions.SuppressThrowing : ConfigureAwaitOptions.None);
                    EnsureCurrent(generation);
                    var expected = _current;
                    if (summary is null && expected is null)
                    {
                        return;
                    }
                    store.Commit(Id, expected, summary, entries, reset, (temporary, next) =>
                    {
                        // 只在原子替换时取得队列锁，不在此锁内等待其他写入者、构造密文或刷新磁盘。
                        lock (_queueLock)
                        {
                            EnsureCurrent(generation);
                            File.Move(temporary, store.IndexPath, overwrite: true);
                            _current = next;
                        }
                    });
                }
                catch
                {
                    if (summary is null)
                    {
                        lock (_queueLock)
                        {
                            _deleted = false;
                        }
                    }
                    throw;
                }
            });
            return _writing;
        }
    }

    private void EnsureCurrent(int generation)
    {
        if (generation != Volatile.Read(ref _generation))
        {
            throw new OperationCanceledException();
        }
    }
}
