using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

/// <summary>同一回复只显示一条待审批命令。每次决定产生独立的卡片身份，全部决定后一起续接。</summary>
public sealed record PendingApprovalItem
{
    private readonly IReadOnlyList<ApprovalCommand> _commands;

    internal PendingApprovalItem(SshSessionService targetSession, long? connectionId, AgentAuthorization authorization, IReadOnlyList<ApprovalCommand> commands)
    {
        TargetSession = targetSession;
        Authorization = authorization;
        ConnectionId = connectionId;
        _commands = commands;
        CommandPreview = commands[0].Preview;
    }

    public SshSessionService TargetSession { get; }
    public long? ConnectionId { get; }
    public ToolApprovalRequestContent Request => Current.Request;
    public string ToolName => Current.ToolName;
    public string CommandPreview { get; init; }
    public string Reason => Current.Reason;
    public AppLangResourceKind RiskLevel => Current.RiskLevel;

    internal AgentAuthorization Authorization { get; }
    internal int Number => Index + 1;
    internal int Count => _commands.Count;
    internal bool HasNext => Number < Count;
    internal List<AIContent> Responses { get; } = [];
    internal AgentToolCallItem Trace => Current.Trace;

    private int Index { get; init; }
    private ApprovalCommand Current => _commands[Index];

    // 仅在会话审批锁内调用。同一组共享决议列表，旧卡片不能再次追加。
    internal PendingApprovalItem? Decide(bool approved)
    {
        Responses.Add(Request.CreateResponse(approved));
        return HasNext ? this with { Index = Number, CommandPreview = _commands[Number].Preview } : null;
    }

    internal void MarkCanceled()
    {
        for (var i = 0; i < Count; i++)
        {
            if (i >= Responses.Count || Responses[i] is ToolApprovalResponseContent { Approved: true })
            {
                _commands[i].Trace.Status = AppLangResources.Get(AppLangResourceKind.TurnCanceled);
            }
        }
    }
}

internal sealed record ApprovalCommand(ToolApprovalRequestContent Request, string ToolName, string Preview, string Reason, AppLangResourceKind RiskLevel, AgentToolCallItem Trace);
