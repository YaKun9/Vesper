using Avalonia.Threading;
using Microsoft.Agents.AI;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>审批项与客户端租约一起转移。最后一项决定后由续接回合负责释放。</summary>
internal sealed record ApprovalContinuation(PendingApprovalItem Item, AiClientLease Lease);

/// <summary>
/// 一个对话只允许一个执行者。传输层可以在生命周期锁内同步撤销执行，
/// 持有此锁时不能反向查询 SSH 状态、操作 UI 或等待取消回调。
/// </summary>
internal sealed class AgentExecution(AgentConversation owner)
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _turn;
    private ApprovalContinuation? _approval;
    private AgentAuthorization _authorization = new(AgentAccessMode.Standard);
    private AgentSession? _session;
    private AgentReconnectHistory _history = new();
    private bool _reconnecting;
    private bool _incomplete;

    internal bool Idle
    {
        get { lock (_gate) { return _turn is null && _approval is null; } }
    }

    internal PendingApprovalItem? Pending
    {
        get { lock (_gate) { return _approval?.Item; } }
    }

    internal AgentAuthorization Authorization
    {
        get { lock (_gate) { return _authorization; } }
    }

    internal AgentSession? Session
    {
        get { lock (_gate) { return _session; } }
    }

    internal bool HasImageHistory
    {
        get { lock (_gate) { return field; } }
        private set;
    }

    // 只有 SDK 接收成功后才消费重连标记。超窗或请求失败时，下一问仍可带上断线前的文字。
    internal void AcceptResponse(AgentSession session, bool hasImages)
    {
        lock (_gate)
        {
            _turn!.Token.ThrowIfCancellationRequested();
            _session = session;
            _reconnecting = false;
            HasImageHistory |= hasImages;
        }
    }

    internal (AgentReconnectHistory History, bool Reconnecting) Register(CancellationTokenSource turn)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(owner.Disposed, owner);
            if (_turn is not null || _approval is not null)
            {
                throw new InvalidOperationException(AppLangResources.Get(LogAnalysisBusy));
            }
            _turn = turn;
            return (_history, _reconnecting);
        }
    }

    internal void Unregister(CancellationTokenSource turn, bool? completed = null)
    {
        lock (_gate)
        {
            if (_turn != turn)
            {
                return;
            }
            _turn = null;
            // 独立日志分析不使用 SDK 对话，不能改变上一轮工具续接状态。
            if (completed.HasValue)
            {
                // 已经断线的回合可能在撤权后才退出，不能把新连接标成待续接。
                _incomplete = _session is not null && !completed.Value;
            }
        }
    }

    internal void Publish(PendingApprovalItem item, AiClientLease lease)
    {
        lock (_gate)
        {
            _turn!.Token.ThrowIfCancellationRequested();
            if (item.Conversation != owner || item.Authorization != _authorization)
            {
                throw new OperationCanceledException(_turn.Token);
            }
            _approval = new ApprovalContinuation(item, lease);
        }
        owner.NotifyApprovalChanged();
    }

    internal ApprovalContinuation? Decide(PendingApprovalItem item, bool approved, CancellationToken ct)
    {
        ApprovalContinuation? continuation = null;
        lock (_gate)
        {
            if (_approval is not { } current || !ReferenceEquals(item, current.Item) || item.Authorization != _authorization)
            {
                throw new InvalidOperationException(AppLangResources.Get(ApprovalExpired));
            }
            if (ct.IsCancellationRequested)
            {
                CancelApproval();
                ct.ThrowIfCancellationRequested();
            }
            if (item.Decide(approved) is { } next)
            {
                _approval = current with { Item = next };
            }
            else
            {
                _approval = null;
                continuation = current;
            }
        }
        item.Trace.Status = AppLangResources.Get(approved ? ApprovalAccepted : ApprovalDeclined);
        owner.NotifyApprovalChanged();
        return continuation;
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _ = _turn?.CancelAsync();
            CancelApproval();
        }
    }

    internal void Invalidate(bool revokeAccess)
    {
        lock (_gate)
        {
            if (revokeAccess)
            {
                _authorization = new AgentAuthorization(AgentAccessMode.Standard);
                foreach (var binding in owner.Targets.Items)
                {
                    binding.RevokeAccess();
                }
            }
            _ = CancelContext();
        }
    }

    internal Task ConnectionEnded(ConversationTarget binding, bool preserveHistory)
    {
        lock (_gate)
        {
            if (binding.Released)
            {
                return Task.CompletedTask;
            }
            binding.RevokeAccess();
            // 取消勾选后该连接仍然可用，但它的失效不能波及其他目标的审批或已选图片。
            if (!binding.IsSelected)
            {
                return Task.CompletedTask;
            }
            owner.Targets.EndGeneration();
            _authorization = new AgentAuthorization(AgentAccessMode.Standard);
            return CancelContext(preserveHistory);
        }
    }

    internal bool ChangeAccess(ConversationTarget binding, AgentAccessMode mode, FullAccessRequest? request)
    {
        AgentAccessMode previous;
        lock (_gate)
        {
            if (owner.Disposed || binding.Released || binding.Owner != owner || (request is not null && request.Expected != _authorization))
            {
                return false;
            }
            previous = binding.Authorization.Mode;
            if (mode == previous)
            {
                return true;
            }
            if (mode > previous && (!owner.CanChangeModel || binding.Manual))
            {
                return false;
            }
            binding.SetAccess(new AgentAuthorization(mode, request));
            if (binding.IsSelected)
            {
                _authorization = new AgentAuthorization(AgentAccessMode.Standard);
                if (_turn is not null || _approval is not null || _incomplete)
                {
                    _ = CancelContext();
                }
            }
        }
        if (previous == AgentAccessMode.Full || mode == AgentAccessMode.Full)
        {
            binding.Terminal.LogAgentAction(AppLangResources.Get(mode == AgentAccessMode.Full ? AgentAccessGrantedLog : AgentAccessRevokedLog));
        }
        binding.NotifyAccess();
        owner.NotifyAgentAccessChanged();
        return true;
    }

    private Task CancelContext(bool preserveHistory = false)
    {
        var canceled = _turn?.CancelAsync() ?? Task.CompletedTask;
        _session = null;
        _reconnecting = preserveHistory;
        if (!preserveHistory)
        {
            // 旧回合可能还在收尾。换掉引用，禁止它把最后几段回复写入新目标的历史。
            _history = new AgentReconnectHistory();
        }
        HasImageHistory = false;
        _incomplete = false;
        CancelApproval();
        return canceled;
    }

    private void CancelApproval()
    {
        if (_approval is not { } current)
        {
            return;
        }
        _approval = null;
        // 断线可能来自 SSH 读线程。先使审批失效，租约归还和显示更新移出传输锁。
        Dispatcher.UIThread.Post(() =>
        {
            current.Lease.Dispose();
            current.Item.MarkCanceled();
            owner.LogAgentAction(AppLangResources.Format(ApprovalRevokedLog, current.Item.ToolName));
            owner.NotifyApprovalChanged();
        });
    }
}
