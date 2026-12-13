using System.Text.RegularExpressions;
using Avalonia.Threading;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;
using Vesper.Settings;

namespace Vesper.Services;

/// <summary>
/// 运维 AI 代理编排服务：按当前配置、权限和回复语言维护共享的 <see cref="ChatClientAgent"/>，
/// 各对话的上下文（<c>AgentSession</c>）与待审批项隔离保存在对应的 <see cref="AgentConversation"/> 上。
/// </summary>
/// <remarks>
/// <para>
/// <b>异步上下文透传</b>：底层 <see cref="ChatClientAgent"/> 在全部会话间复用，其注册的工具委托不接受会话参数；
/// 因此在每次 <c>RunTurnAsync</c> 内通过 <c>AsyncLocal&lt;AgentTurnContext?&gt;</c>（<c>_turnContext</c>）绑定发起回合的
/// 目标会话与流式消息对象，保证用户中途切换标签页时工具仍作用于原会话，绝不读取界面当前选中项。
/// </para>
/// <para>
/// <b>工具安全边界</b>：<c>read_terminal_tail</c>（脱敏尾部）、<c>read_remote_file</c>（SFTP 128 KiB 上限 + 脱敏）与
/// <c>run_readonly_probe</c> 与 <c>run_health_check</c>（严格白名单映射，禁止拼接任意命令）免审执行。
/// 自定义命令在只读模式下不可用，标准模式由 <see cref="ApprovalRequiredAIFunction"/> 逐项审批，完全访问须在交付前核验本次连接的授权。
/// </para>
/// </remarks>
public sealed partial class OpsAgentService
{
    private static readonly AsyncLocal<AgentTurnContext?> _turnContext = new();

    private readonly SessionManager _sessionManager;
    private readonly AiClientPool _clients = new();

    public OpsAgentService(SessionManager sessionManager)
    {
        _sessionManager = sessionManager;
        sessionManager.Conversations.CatalogChanged += OnCatalogChanged;
        sessionManager.Conversations.Closing += OnClosing;
    }

    internal static AgentTurnContext? CurrentTurn => _turnContext.Value;

    public Task AskAsync(AgentConversation conversation, AiSettings aiSettings, string userPrompt, AgentChatMessage assistantMessage, CancellationToken ct = default)
    {
        return AskAsync(conversation, aiSettings, userPrompt, assistantMessage, [], conversation.InputConnectionId, conversation.Authorization, ct);
    }

    /// <summary>
    /// 恢复被 <see cref="ToolApprovalRequestContent"/> 挂起的工具调用回合。
    /// 必须通过引用相等校验 <paramref name="pending"/> 仍属于 <paramref name="conversation"/> 且是其当前挂起项，
    /// 防止跨标签页串会话，或连接断开/重连作废上下文后误提交过期待审批项。
    /// </summary>
    public Task ResolveApprovalAsync(AgentConversation conversation, AiSettings aiSettings, PendingApprovalItem pending, bool approved, AgentChatMessage assistantMessage, CancellationToken ct = default)
    {
        if (ReferenceEquals(pending, conversation.PendingApproval) && !pending.Batch.Current(aiSettings))
        {
            conversation.InvalidateAgentContext();
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
        }
        if (!ReferenceEquals(pending.Conversation, conversation) || conversation.Plan.Paused)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
        }

        var continuation = conversation.Execution.Decide(pending, approved, ct);
        if (!approved)
        {
            conversation.LogAgentAction(AppLangResources.Format(AppLangResourceKind.CommandDeniedLog, pending.ToolName));
        }

        // SDK 会在下一轮自动拒绝本轮所有缺少答复的审批请求，不能在中间决定时续接。
        if (continuation is null)
        {
            return Task.CompletedTask;
        }
        return RunTurnAsync(conversation, conversation.InputConnectionId, pending.Authorization, aiSettings, assistantMessage, null, continuation, ct);
    }

    internal static string SummarizeCommand(string command)
    {
        var lines = SensitiveDataRedactor.Redact(command).AsSpan().EnumerateLines();
        const int MaxFirstLineLength = 60;
        var first = string.Empty;
        var count = 0;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.IsEmpty)
            {
                continue;
            }
            if (++count == 1)
            {
                first = trimmed.Length > MaxFirstLineLength ? $"{trimmed[..MaxFirstLineLength]}…" : trimmed.ToString();
            }
        }
        return count > 1 ? AppLangResources.Format(AppLangResourceKind.CommandSummaryMoreLines, first, count - 1) : first;
    }

    // 仅用于审批卡片的高危视觉标识，不参与授权。
    internal static AppLangResourceKind ClassifyRisk(string command)
    {
        var isHighRisk = HighRiskRegex().IsMatch(command);
        return isHighRisk ? AppLangResourceKind.HighRisk : AppLangResourceKind.CommandRequiresApproval;
    }

    internal AiClientLease RentClient(AiSettings settings) => _clients.Rent(settings);

    internal void RetireClients(Func<AiModelRef, long, bool> keep) => _clients.Retire(keep);

    internal Task AskAsync(AgentConversation conversation, AiSettings aiSettings, string userPrompt, AgentChatMessage assistantMessage, IReadOnlyList<AgentImage> images, long? connectionId, AgentAuthorization authorization, CancellationToken ct = default)
    {
        ChatMessage message;
        if (images.Count == 0)
        {
            message = new ChatMessage(ChatRole.User, userPrompt);
        }
        else
        {
            var contents = new List<AIContent>(images.Count + 1);
            if (userPrompt.IsNotEmpty())
            {
                contents.Add(new TextContent(userPrompt));
            }
            foreach (var image in images)
            {
                contents.Add(new DataContent(image.Data, image.MediaType));
            }
            message = new ChatMessage(ChatRole.User, contents);
        }
        return RunTurnAsync(conversation, connectionId, authorization, aiSettings, assistantMessage, message, null, ct);
    }

    [GeneratedRegex(@"(?i)\b(rm\s+-rf|mkfs|dd\s+if=|reboot|shutdown|poweroff|iptables\s+-F|chmod\s+777|DROP\s+DATABASE)\b", RegexOptions.Compiled)]
    private static partial Regex HighRiskRegex();

    private static ChatClientAgent CreateAgent(IChatClient client, AgentAccessMode? mode)
    {
        // 所有工具和指令均由本次 RunOptions 提供。混批完整交给应用，避免 SDK 提前提交自动项。
        return new ChatClientAgent(client, new ChatClientAgentOptions
        {
            Name = "VesperOps",
            DisableApprovalNotRequiredFunctionBypassing = true,
        });
    }

    private static async Task<ApprovalBatch?> ReceiveTurnAsync(AgentTurnContext context, ChatClientAgent agent, AgentSession session, ChatClientAgentRunOptions options, IReadOnlyList<ChatMessage> messages)
    {
        while (true)
        {
            var batch = await ReceiveAsync(context, agent, session, options, messages);
            context.EnsureCurrent();
            context.Conversation.Execution.AcceptResponse(session, messages[^1].Contents.Any(c => c is DataContent));
            if (batch is null || batch.Manual.Count > 0)
            {
                return batch;
            }
            // 整批只有策略自动处理的项目。只续接本批结果，不重复传入历史和提问。
            messages = [batch.Responses()];
            context.Batch = batch;
        }
    }

    private static Task<ApprovalBatch?> ReceiveAsync(AgentTurnContext context, ChatClientAgent agent, AgentSession session, ChatClientAgentRunOptions options, IReadOnlyList<ChatMessage> messages)
    {
        return Task.Run(async () =>
        {
            ApprovalBatch? batch = null;
            var ct = context.Token;
            try
            {
                await foreach (var update in agent.RunStreamingAsync(messages, session, options, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextContent text when text.Text.IsNotEmpty():
                                context.AssistantMessage.AppendDelta(text.Text);
                                break;
                            case ToolApprovalRequestContent request:
                                await Dispatcher.UIThread.Resume();
                                context.EnsureCurrent();
                                batch ??= new ApprovalBatch(context);
                                batch.Add(request);
                                break;
                        }
                    }
                }
                return batch;
            }
            catch when (batch is not null)
            {
                await Dispatcher.UIThread.Resume();
                foreach (var item in batch.Manual)
                {
                    item.Trace!.Status = AppLangResources.Get(ct.IsCancellationRequested ? AppLangResourceKind.TurnCanceled : AppLangResourceKind.ToolFailed);
                }
                throw;
            }
        }, context.Token);
    }

    private void OnCatalogChanged()
    {
        RetireClients(static (reference, revision) => AppSettings.Current.Ai.Resolve(reference)?.Revision == revision);
    }

    private void OnClosing()
    {
        _sessionManager.Conversations.CatalogChanged -= OnCatalogChanged;
        _sessionManager.Conversations.Closing -= OnClosing;
        _clients.Close();
    }

    private async Task RunTurnAsync(AgentConversation conversation, long? connectionId, AgentAuthorization authorization, AiSettings settings, AgentChatMessage assistantMessage, ChatMessage? question, ApprovalContinuation? continuation, CancellationToken externalCt)
    {
        await Dispatcher.UIThread.Resume();
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = turnCts.Token;
        var previous = _turnContext.Value;
        var completed = false;
        // 在技能正文注入前保留可见提问。审批续接仍归入原问题。
        var prompt = assistantMessage.Question?.Text ?? question?.Text;
        // 最后一张审批卡和租约一起移交。即使生成拒绝记录或校验预算时失败，也必须归还租约。
        var lease = continuation?.Lease;
        try
        {
            var (history, reconnecting) = conversation.Execution.Register(turnCts);
            var resuming = continuation?.Item.Batch;
            var context = new AgentTurnContext(conversation, assistantMessage, authorization, settings, resuming, ct);
            if (connectionId != conversation.InputConnectionId)
            {
                throw new OperationCanceledException(ct);
            }
            context.EnsureCurrent();
            if (resuming is not null && (lease is null || !lease.Matches(settings) || !resuming.Current(settings)))
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
            }

            conversation.Plan.BeginTurn(resuming is not null);
            var message = resuming is null ? question! : resuming.Responses();
            lease ??= RentClient(settings);
            var tools = AgentTools.Build(context);
            var chat = AiRequestPolicy.Options(settings);
            chat.Instructions = AgentTools.Instructions(context);
            chat.Tools = tools;
            if (resuming is null)
            {
                var available = tools.Select(t => t.Name);
                if (context.ToolsAllowed)
                {
                    available = available.Concat(context.External.Select(t => t.ToolName));
                }
                await conversation.Skills.PrepareAsync(message, available, ct);
                context.EnsureCurrent();
            }
            var agent = lease.GetAgent(tools.Count == 0 ? null : conversation.AgentAccess, CreateAgent);
            var session = conversation.AgentSession ?? await agent.CreateSessionAsync(ct);
            context.EnsureCurrent();
            IReadOnlyList<ChatMessage> messages = [message];
            if (reconnecting && history.HasTurns)
            {
                chat.Instructions += $"\n{AppLangResources.Get(AppLangResourceKind.AgentReconnectInstructions)}";
                messages = history.Restore(message);
            }
            _turnContext.Value = context;
            try
            {
                var options = new ChatClientAgentRunOptions(chat);
                var batch = await ReceiveTurnAsync(context, agent, session, options, messages);
                if (batch is null)
                {
                    completed = true;
                }
                else
                {
                    conversation.Execution.Publish(new PendingApprovalItem(conversation, authorization, batch), lease);
                    lease = null;
                }
            }
            finally
            {
                if (context.Targets.Length != 0)
                {
                    history.Record(prompt, context);
                }
            }
        }
        finally
        {
            _turnContext.Value = previous;
            lease?.Dispose();
            conversation.Execution.Unregister(turnCts, completed);
        }
    }
}
