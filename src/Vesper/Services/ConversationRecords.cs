using CommunityToolkit.Mvvm.ComponentModel;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;

namespace Vesper.Services;

/// <summary>历史只接收允许落盘的消息。文件分析、审批卡和原始工具输出从不进入此通道。</summary>
public sealed partial class ConversationRecords : ObservableObject
{
    private readonly AgentConversation _owner;
    private ConversationHistory? _history;
    private HistoryState _state;
    private int _prepared;
    private bool _unknown;
    private bool _loading;
    private int _generation;

    internal ConversationRecords(AgentConversation owner, ConversationHistory? history)
    {
        _owner = owner;
        _history = history;
        _state = history?.Snapshot?.State ?? HistoryState.Idle;
        // 重启后没有在途调用。保留未核实标志，后续普通问答不能覆盖缺失的执行回执。
        _unknown = _state == HistoryState.Prepared;
        Remaining = history?.Count ?? 0;
        Updated = history?.Snapshot?.UpdatedUtc ?? DateTimeOffset.UtcNow;
    }

    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    public bool HasEarlier => Remaining > 0;
    public bool Enabled => _history is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEarlier))]
    internal partial int Remaining { get; private set; }

    internal DateTimeOffset Updated { get; private set; }

    internal void Start()
    {
        if (AppSettings.Current.Ai.SaveHistory)
        {
            _history = _owner.Manager.Store.Create(_owner.Id);
            Changed();
        }
    }

    internal async Task EnableAsync()
    {
        if (Enabled)
        {
            return;
        }
        _owner.Manager.Include(_owner);
        _history ??= _owner.Manager.Store.Create(_owner.Id);
        OnPropertyChanged(nameof(Enabled));
        var entries = _owner.ChatMessages.Where(m => m.Transferable && !m.IsStreaming).Select(ToEntry).ToArray();
        await _history.SaveAsync(Summary(), entries);
    }

    internal async Task DeleteAsync()
    {
        if (_history is not { } history)
        {
            return;
        }
        _generation++;
        await history.DeleteAsync();
        _history = null;
        Remaining = 0;
        Error = string.Empty;
        OnPropertyChanged(nameof(Enabled));
    }

    internal async Task LoadEarlierAsync()
    {
        if (!HasEarlier || _loading || _history is not { } history)
        {
            return;
        }
        _loading = true;
        var generation = _generation;
        try
        {
            var page = await history.ReadPageAsync(Remaining);
            if (generation != _generation)
            {
                return;
            }
            var firstLoad = Remaining == history.Count && !_owner.HasChatMessages;
            for (var i = page.Length - 1; i >= 0; i--)
            {
                var entry = page[i];
                var message = AgentChatMessage.Restore(entry);
                _owner.ChatMessages.Insert(0, message);
                if (entry.HasImages)
                {
                    _owner.ChatMessages.Insert(1, AgentChatMessage.CreateNotice(AppLangResources.Get(AppLangResourceKind.PastAttachment)));
                }
            }
            Remaining -= page.Length;
            if (firstLoad)
            {
                var key = _state switch
                {
                    HistoryState.Prepared => AppLangResourceKind.CommandResultUnknown,
                    HistoryState.Running => AppLangResourceKind.InterruptedConversation,
                    _ => AppLangResourceKind.ReadOnlyHistoryContext,
                };
                _owner.ChatMessages.Add(AgentChatMessage.CreateNotice(AppLangResources.Get(key)));
            }
        }
        finally
        {
            _loading = false;
        }
    }

    internal void Clear()
    {
        _generation++;
        Remaining = 0;
        _state = HistoryState.Idle;
        _unknown = false;
        _prepared = 0;
        if (_history is { } history)
        {
            Observe(history.ClearAsync(Summary()));
        }
    }

    internal void Changed()
    {
        if (_history is { } history)
        {
            Observe(history.SaveAsync(Summary()));
        }
    }

    internal void Begin(AgentChatMessage? question)
    {
        Updated = DateTimeOffset.UtcNow;
        _state = HistoryState.Running;
        if (question is not null)
        {
            // 连接中的问题已提前显示。首次真正交付的问题才参与命名和保存。
            if (!_owner.Named && question.Text.HasValue() && !_owner.ChatMessages.Any(item => item.IsUser && item.Transferable))
            {
                var title = SensitiveDataRedactor.Redact(question.Text).Split('\n', 2)[0].Trim();
                _owner.Title = title.Length > 42 ? string.Concat(title.AsSpan(0, 42), "…") : title;
            }
            Identify(question);
        }
        if (_history is { } history)
        {
            Observe(history.SaveAsync(Summary(), question is null ? null : [ToEntry(question)]));
        }
    }

    internal void Finish(AgentChatMessage? reply, HistoryState state)
    {
        Updated = DateTimeOffset.UtcNow;
        _state = _owner.HasPendingApproval ? HistoryState.Running : state;
        if (reply is not null)
        {
            Identify(reply);
        }
        if (_history is { } history)
        {
            Observe(history.SaveAsync(Summary(), reply is not null && reply.Text.HasValue() ? [ToEntry(reply)] : null));
        }
    }

    internal async Task BeforeExecutionAsync()
    {
        if (_history is not { } history)
        {
            return;
        }
        _prepared++;
        try
        {
            await history.SaveAsync(Summary());
        }
        catch (Exception ex)
        {
            _prepared--;
            Report(ex);
            throw;
        }
    }

    internal async Task ExecutionFinishedAsync(string status, bool submitted, bool completed, string? hostId = null)
    {
        if (_history is not { } history || _prepared == 0)
        {
            return;
        }
        _prepared--;
        _unknown |= submitted && !completed;
        var summary = Summary();
        var entry = new HistoryEntry(Guid.NewGuid(), DateTimeOffset.UtcNow, AgentMessageRole.Notice, status, false, hostId, summary.ServiceId, summary.ModelId);
        try
        {
            await history.SaveAsync(summary, [entry]);
        }
        catch (Exception ex)
        {
            Report(ex);
            throw;
        }
    }

    internal async Task FlushAsync()
    {
        if (_history is { } history)
        {
            await history.FlushAsync().ConfigureAwait(false);
        }
    }

    private static HistoryEntry ToEntry(AgentChatMessage message)
    {
        return new HistoryEntry(message.MessageId, message.CreatedUtc, message.Role, message.Text, message.Images.Count != 0, message.SourceHost, message.SourceModel?.ServiceId, message.SourceModel?.ModelId);
    }

    private void Identify(AgentChatMessage message)
    {
        message.SourceModel = _owner.Model;
        message.SourceHost = _owner.HostId;
        message.Transferable = message.Role != AgentMessageRole.Notice;
    }

    private HistorySummary Summary()
    {
        var state = _prepared > 0 || _unknown ? HistoryState.Prepared : _state;
        return new HistorySummary(_owner.Id, _owner.Title, Updated, _owner.Archived, _owner.Pinned, _owner.Model?.ServiceId, _owner.Model?.ModelId, _owner.Reasoning, state, _owner.Named, _owner.Targets.References, _owner.Skills.Preferences, _owner.Mcp.References);
    }

    private async void Observe(Task write)
    {
        var generation = _generation;
        try
        {
            await write;
            if (generation == _generation)
            {
                Error = string.Empty;
            }
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                Report(ex);
            }
        }
    }

    private void Report(Exception error)
    {
        Error = AppLangResources.Format(AppLangResourceKind.HistoryWriteFailed, SensitiveDataRedactor.Redact(error.Message));
    }
}
