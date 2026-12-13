using System.Globalization;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

internal sealed record ToolTarget(ConversationTarget Binding, long? ConnectionId, long Generation, AgentAuthorization Access)
{
    internal SshSessionService Session => Binding.Terminal;
    internal TargetIdentity Identity => new(Binding.Id, ConnectionId, Generation);

    // 命令提交前只复核当前绑定，不取其他主机的传输锁。
    internal void EnsureCurrent(AiSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var active = !Binding.Released && !Binding.Manual && Session.AgentTrusted && Binding.IsSelected && Binding.Generation == Generation;
        if (!active || Binding.Authorization != Access || ConnectionId != Session.AgentConnectionId || !Access.Allows(ConnectionId, settings))
        {
            throw new OperationCanceledException(ct);
        }
    }
}

internal sealed class AgentTurnContext
{
    private readonly long _revision;

    internal AgentTurnContext(AgentConversation conversation, AgentChatMessage answer, AgentAuthorization authorization, AiSettings settings, ApprovalBatch? batch, CancellationToken ct)
    {
        Conversation = conversation;
        AssistantMessage = answer;
        Authorization = authorization;
        Settings = settings;
        Token = ct;
        Batch = batch;
        TurnId = batch?.TurnId ?? Guid.NewGuid();
        Results = batch?.Results ?? [];
        _revision = conversation.Revision;
        Stage = conversation.Plan.Stage;
        Targets = [.. conversation.Targets.Selected.Select(t => new ToolTarget(t, t.Terminal.AgentConnectionId, t.Generation, t.Authorization))];
        External = [.. conversation.Mcp.Capture().Where(tool => conversation.Plan.AllowsShell || tool.AllowInDiagnostics)];
    }

    internal static FunctionCallContent Call => FunctionInvokingChatClient.CurrentContext!.CallContent;

    internal AgentConversation Conversation { get; }
    internal AgentChatMessage AssistantMessage { get; }
    internal AgentAuthorization Authorization { get; }
    internal AiSettings Settings { get; }
    internal CancellationToken Token { get; }
    internal Guid TurnId { get; }
    // 续接仍属原回合。已执行的调用不能再次交付，后续审批也能核对前一批的依赖。
    internal Dictionary<string, bool> Results { get; }
    internal List<string> Receipts { get; } = [];
    internal WorkStage Stage { get; }
    internal ToolTarget[] Targets { get; }
    internal McpTool[] External { get; }
    internal ApprovalBatch? Batch { get; set; }
    internal bool ToolsAllowed => Settings.Capabilities.Tools != false;
    internal bool ShellAllowed => ToolsAllowed && Conversation.Plan.AllowsShell && Targets.Any(t => t.Access.Mode != AgentAccessMode.ReadOnly);

    internal static string? Argument(FunctionCallContent call, string name)
    {
        return call.Arguments is { } arguments && arguments.TryGetValue(name, out var argument) ? argument?.ToString() : null;
    }

    internal void EnsureCurrent()
    {
        Token.ThrowIfCancellationRequested();
        if (_revision != Conversation.Revision || Conversation.Authorization != Authorization || Stage != Conversation.Plan.Stage)
        {
            throw new OperationCanceledException(Token);
        }
        foreach (var target in Targets)
        {
            target.EnsureCurrent(Settings, Token);
        }
        if (External.Any(tool => !tool.IsCurrent))
        {
            throw new OperationCanceledException(Token);
        }
    }

    internal async Task BeforeRequestAsync(CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        await Conversation.Plan.WaitAsync(ct);
        EnsureCurrent();
        Conversation.Plan.Request();
        AssistantMessage.WaitForToolSummary();
    }

    internal ToolTarget? Resolve(string? key)
    {
        if (key.IsEmpty())
        {
            return Targets is [var single] ? single : null;
        }
        return Array.Find(Targets, t => t.Binding.Key == key);
    }

    internal async Task<WorkEvidence> BeginAsync(ToolTarget? target, string source, string operation, AppLangResourceKind policy, CancellationToken ct, JsonElement? arguments = null, WorkCheck? check = null)
    {
        await Dispatcher.UIThread.Resume();
        await Conversation.Plan.WaitAsync(ct);
        EnsureCurrent();
        var call = Call;
        if (!Results.TryAdd(call.CallId, false))
        {
            throw new InvalidOperationException(AppLangResources.Get(ApprovalExpired));
        }
        var evidence = Conversation.Plan.Start(TurnId, call.CallId, target?.Identity, source, operation, policy, check);
        var dependency = arguments.HasValue ? null : Argument(call, "dependsOn");
        if (dependency.HasValue() && !Results.GetValueOrDefault(dependency))
        {
            evidence.Finish(false, AppLangResources.Get(WorkspaceSkipped));
            throw new InvalidOperationException(evidence.Result);
        }
        if (arguments.HasValue || (call.Name == "exec_shell_command" && target?.Access.Mode == AgentAccessMode.Standard))
        {
            if (Batch is null || !Batch.Confirmed(call, target, arguments))
            {
                Finish(evidence, false, AppLangResources.Get(ApprovalExpired));
                throw new InvalidOperationException(evidence.Result);
            }
        }
        return evidence;
    }

    internal void Finish(WorkEvidence item, bool success, string result, bool unknown = false)
    {
        Results[item.Call] = success;
        Conversation.Plan.Report(item, success, result, unknown);
        // 只记录 SSH 工具的终态。审批、界面进度、工具参数和远端返回正文均不进入重连历史。
        if (item.Target is { } binding)
        {
            var target = Array.Find(Targets, t => t.Binding.Id == binding)!;
            var host = SensitiveDataRedactor.Redact(target.Binding.DisplayName);
            var time = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            Receipts.Add(AppLangResources.Format(AgentReconnectReceipt, time, host, Call.Name, result));
        }
    }
}
