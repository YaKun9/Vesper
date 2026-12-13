using System.Text.Json;
using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>一批工具只有人工决定进入卡片。SDK 续接时按原顺序逐项返回策略判定和用户决定。</summary>
public sealed record PendingApprovalItem
{
    internal PendingApprovalItem(AgentConversation conversation, AgentAuthorization authorization, ApprovalBatch batch)
    {
        Conversation = conversation;
        Authorization = authorization;
        Batch = batch;
    }

    public AgentConversation Conversation { get; }
    public long? ConnectionId => Current.Target?.ConnectionId;
    public ToolApprovalRequestContent Request => Current.Request;
    public string ToolName => Current.Name;
    public string CommandPreview => Current.Preview;
    public string Reason => Current.Reason;
    public AppLangResourceKind RiskLevel => Current.Risk;
    public bool IsMcp => Current.External is not null;
    public string Source => Current.Source;

    internal ConversationTarget? Target => Current.Target?.Binding;
    internal string RiskSummary
    {
        get
        {
            if (IsMcp)
            {
                return AppLangResources.Format(WorkspaceMcpApproval, Source, ToolName);
            }
            return AppLangResources.Format(ApprovalRiskSummary, AppLangResources.Get(RiskLevel), ToolName, Target!.DisplayName, Target.Terminal.EndpointSummary);
        }
    }

    internal bool CanInject
    {
        get
        {
            if (IsMcp || Target is not { Terminal.HasTerminal: true, Manual: false, Authorization.Mode: AgentAccessMode.Standard } target)
            {
                return false;
            }
            return ConnectionId.HasValue && target.Terminal.AgentConnectionId == ConnectionId && !CommandPreview.Any(char.IsControl);
        }
    }
    internal ApprovalBatch Batch { get; }
    internal AgentAuthorization Authorization { get; }
    internal int Number => Index + 1;
    internal int Count => Batch.Manual.Count;
    internal bool HasNext => Number < Count;
    internal AgentToolCallItem Trace => Current.Trace!;
    private int Index { get; init; }
    private ApprovalCall Current => Batch.Manual[Index];

    internal PendingApprovalItem? Decide(bool approved)
    {
        Current.Allowed = approved;
        return HasNext ? this with { Index = Number } : null;
    }

    internal void MarkCanceled()
    {
        foreach (var item in Batch.Manual.Where(item => item.Allowed != false))
        {
            item.Trace!.Status = AppLangResources.Get(TurnCanceled);
        }
    }
}

internal sealed class ApprovalCall(ToolApprovalRequestContent request, FunctionCallContent call, ToolTarget? target, McpTool? external, JsonElement? arguments)
{
    internal ToolApprovalRequestContent Request { get; } = request;
    internal FunctionCallContent Call { get; } = call;
    internal ToolTarget? Target { get; } = target;
    internal McpTool? External { get; } = external;
    internal JsonElement? Arguments { get; } = arguments;
    internal string Name => External?.ToolName ?? Call.Name;
    internal string Source => External?.ServiceName ?? Target?.Binding.Summary ?? Name;
    internal string Reason { get; init; } = string.Empty;
    internal string Preview { get; init; } = string.Empty;
    internal AppLangResourceKind Risk { get; init; }
    internal AgentToolCallItem? Trace { get; init; }
    internal bool? Allowed { get; set; }

    internal bool IsCurrent()
    {
        if (External?.IsCurrent == false || (Arguments is { } expected && !JsonElement.DeepEquals(expected, McpTool.Arguments(Call.Arguments))))
        {
            return false;
        }
        if (Call.Name == "exec_shell_command" && Trace is not null && Preview != AgentTurnContext.Argument(Call, "command"))
        {
            return false;
        }
        if (Target is not { } target)
        {
            return true;
        }
        var binding = target.Binding;
        return !binding.Manual && !binding.Released && target.ConnectionId == target.Session.AgentConnectionId && target.Access == binding.Authorization && binding.Generation == target.Generation;
    }
}

internal sealed class ApprovalBatch(AgentTurnContext context)
{
    private readonly Dictionary<string, ApprovalCall> _calls = [];

    internal Guid TurnId => context.TurnId;
    internal Dictionary<string, bool> Results => context.Results;
    internal List<ApprovalCall> Manual { get; } = [];

    internal void Add(ToolApprovalRequestContent request)
    {
        if (request.ToolCall is not FunctionCallContent call || _calls.ContainsKey(call.CallId) || Results.ContainsKey(call.CallId))
        {
            throw new InvalidOperationException(AppLangResources.Get(ApprovalExpired));
        }
        var external = Array.Find(context.External, tool => tool.Name == call.Name);
        var target = external is null ? context.Resolve(AgentTurnContext.Argument(call, "bindingId")) : null;
        var shell = call.Name == "exec_shell_command";
        var permitted = context.ToolsAllowed && call.Name switch
        {
            "read_skill_reference" => context.Conversation.Skills.HasReferences,
            "exec_shell_command" => context.ShellAllowed && target is not null && target.Access.Mode != AgentAccessMode.ReadOnly,
            "run_health_check" or "run_readonly_probe" or "read_remote_file" => target is not null,
            "read_terminal_tail" => target?.Session.HasTerminal == true,
            _ => external is not null && external.IsCurrent,
        };

        // 自动项和禁止项不占人工审批卡。与人工项在同一批时必须一起等待。
        if (!permitted || external is null && (!shell || target!.Access.Mode == AgentAccessMode.Full))
        {
            _calls.Add(call.CallId, new ApprovalCall(request, call, target, external, null) { Allowed = permitted });
            return;
        }

        var arguments = external is null ? (JsonElement?)null : McpTool.Arguments(call.Arguments);
        external?.Validate(arguments!.Value);
        var preview = arguments?.GetRawText() ?? AgentTurnContext.Argument(call, "command");
        if (preview.IsBlank())
        {
            throw new InvalidOperationException(AppLangResources.Get(ToolRejectedArguments));
        }
        var reason = external is null ? AgentTurnContext.Argument(call, "reason") ?? string.Empty : AppLangResources.Format(WorkspaceMcpReason, external.ServiceName);
        var risk = external is null ? OpsAgentService.ClassifyRisk(preview) : CommandRequiresApproval;
        var name = external?.ToolName ?? call.Name;
        var summary = external?.ServiceName ?? OpsAgentService.SummarizeCommand(preview);
        var trace = context.AssistantMessage.RecordToolCall(name, summary, AppLangResources.Format(AwaitingApproval, AppLangResources.Get(risk)), target?.Binding.DisplayName);
        var item = new ApprovalCall(request, call, target, external, arguments)
        {
            Preview = preview,
            Risk = risk,
            Reason = reason,
            Trace = trace,
        };
        _calls.Add(call.CallId, item);
        Manual.Add(item);
        target?.Session.LogAgentAction(AppLangResources.Format(AwaitingApprovalLog, name, AppLangResources.Get(risk)));
    }

    internal bool Current(AiSettings settings)
    {
        if (context.Settings.Reference != settings.Reference || context.Settings.Revision != settings.Revision)
        {
            return false;
        }
        return context.Conversation.Authorization == context.Authorization && context.Conversation.Plan.Stage == context.Stage && _calls.Values.All(item => item.IsCurrent());
    }

    internal bool Confirmed(FunctionCallContent call, ToolTarget? target, JsonElement? arguments)
    {
        if (!_calls.TryGetValue(call.CallId, out var saved) || saved.Allowed != true || saved.Call.Name != call.Name || saved.Target != target || saved.External?.IsCurrent == false)
        {
            return false;
        }
        if (arguments is { } value)
        {
            return saved.Arguments is { } expected && JsonElement.DeepEquals(value, expected);
        }
        return saved.Preview == AgentTurnContext.Argument(call, "command") && AgentTurnContext.Argument(saved.Call, "dependsOn") == AgentTurnContext.Argument(call, "dependsOn");
    }

    internal ChatMessage Responses()
    {
        var replies = new List<AIContent>(_calls.Count);
        foreach (var item in _calls.Values)
        {
            var allowed = item.Allowed!.Value;
            if (!allowed)
            {
                Results.Add(item.Call.CallId, false);
                context.Conversation.Plan.Reject(TurnId, item.Call.CallId, item.Target?.Binding, item.Source, item.Name);
            }
            replies.Add(item.Request.CreateResponse(allowed));
        }
        return new ChatMessage(ChatRole.User, replies);
    }
}
