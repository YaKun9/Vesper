using System.ComponentModel;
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

    public Task AskAsync(AgentConversation conversation, AiSettings aiSettings, string userPrompt, AgentChatMessage assistantMessage, CancellationToken ct = default)
        => AskAsync(conversation, aiSettings, userPrompt, assistantMessage, [], conversation.InputConnectionId, conversation.Authorization, ct);

    /// <summary>
    /// 恢复被 <see cref="ToolApprovalRequestContent"/> 挂起的工具调用回合。
    /// 必须通过引用相等校验 <paramref name="pending"/> 仍属于 <paramref name="conversation"/> 且是其当前挂起项，
    /// 防止跨标签页串会话，或连接断开/重连作废上下文后误提交过期待审批项。
    /// </summary>
    public Task ResolveApprovalAsync(AgentConversation conversation, AiSettings aiSettings, PendingApprovalItem pending, bool approved, AgentChatMessage assistantMessage, CancellationToken ct = default)
    {
        if (!ReferenceEquals(pending.Conversation, conversation) || pending.ConnectionId != conversation.InputConnectionId || !conversation.TryDecideApproval(pending, approved, ct))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
        }

        if (!approved)
        {
            conversation.LogAgentAction(AppLangResources.Format(AppLangResourceKind.CommandDeniedLog, pending.ToolName));
        }

        // SDK 会在下一轮自动拒绝本轮所有缺少答复的审批请求，不能在中间决定时续接。
        if (pending.HasNext)
        {
            return Task.CompletedTask;
        }
        return RunTurnAsync(conversation, pending.ConnectionId, pending.Authorization, aiSettings, assistantMessage, new ChatMessage(ChatRole.User, pending.Responses), ct);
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

    internal AiClientLease RentClient(AiSettings settings) => _clients.Rent(settings);

    internal void RetireClients(Func<AiModelRef, long, bool> keep) => _clients.Retire(keep);

    internal Task AskAsync(AgentConversation conversation, AiSettings aiSettings, string userPrompt, AgentChatMessage assistantMessage,
        IReadOnlyList<AgentImage> images, long? connectionId, AgentAuthorization authorization, CancellationToken ct = default)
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
        return RunTurnAsync(conversation, connectionId, authorization, aiSettings, assistantMessage, message, ct);
    }

    private static AgentTurnContext RequireTurnContext()
    {
        var context = _turnContext.Value ?? throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.MissingAgentContext));
        context.EnsureCurrent();
        return context;
    }

    private static (string Command, string Reason) ExtractShellCommandArgs(FunctionCallContent? fnCall)
    {
        if (fnCall?.Arguments is { Count: > 0 } args)
        {
            var cmd = args.TryGetValue("command", out var c) && c is not null ? c.ToString() ?? string.Empty : string.Empty;
            var reason = args.TryGetValue("reason", out var r) && r is not null ? r.ToString() ?? string.Empty : string.Empty;
            if (cmd.IsNotEmpty())
            {
                return (cmd, reason);
            }

            return (string.Join(", ", args.Select(kv => $"{kv.Key}={kv.Value}")), reason);
        }

        return (fnCall?.Name ?? AppLangResources.Get(AppLangResourceKind.UnknownOperation), string.Empty);
    }

    // 仅用于审批卡片的高危视觉标识，不参与授权。
    private static AppLangResourceKind ClassifyRisk(string command)
    {
        var isHighRisk = HighRiskRegex().IsMatch(command);
        return isHighRisk ? AppLangResourceKind.HighRisk : AppLangResourceKind.CommandRequiresApproval;
    }

    [GeneratedRegex(@"(?i)\b(rm\s+-rf|mkfs|dd\s+if=|reboot|shutdown|poweroff|iptables\s+-F|chmod\s+777|DROP\s+DATABASE)\b", RegexOptions.Compiled)]
    private static partial Regex HighRiskRegex();

    [Description("Run a custom shell command on the current SSH host under the session's active access policy.")]
    private static async Task<string> ExecShellCommandAsync(
        [Description("Complete Linux shell command to run.")] string command,
        [Description("Briefly explain the command's purpose, scope of impact, and how to roll back.")] string reason,
        CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        var ctx = RequireTurnContext();
        var automatic = ctx.Authorization.Mode == AgentAccessMode.Full;
        var running = automatic ? AppLangResourceKind.AutomaticCommandRunning : AppLangResourceKind.ApprovedCommandRunning;
        var trace = ctx.AssistantMessage.RecordToolCall("exec_shell_command", SummarizeCommand(command), AppLangResources.Get(running));
        var began = false;
        var submitted = false;
        var completed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.ConnectionId is not { } id)
            {
                throw new InvalidOperationException(AppLangResources.Format(AppLangResourceKind.SessionNotConnected, ctx.Session.HostName));
            }
            await ctx.Conversation.Records.BeforeExecutionAsync();
            began = true;
            ctx.EnsureCurrent();
            var (exitCode, stdout, stderr) = await ctx.Session.ExecuteRemoteCommandAsync(id, command, ct, AuthorizeSubmission);
            completed = true;
            trace.Status = AppLangResources.Format(AppLangResourceKind.CommandExecuted, exitCode);
            // 先按各段长度分配一次。大输出用插值会在共享池里留下两次扩容的字符数组。
            return string.Concat(trace.Status, "\nSTDOUT:\n", stdout, "\nSTDERR:\n", stderr);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            trace.Status = AppLangResources.Get(submitted ? AppLangResourceKind.CommandResultUnknown : AppLangResourceKind.TurnCanceled);
            throw;
        }
        catch (Exception ex)
        {
            trace.Status = AppLangResources.Get(submitted ? AppLangResourceKind.CommandResultUnknown : AppLangResourceKind.ToolFailed);
            return AppLangResources.Format(AppLangResourceKind.CommandExecutionFailed, SensitiveDataRedactor.Redact(ex.Message));
        }
        finally
        {
            var log = automatic ? AppLangResourceKind.AutomaticCommandLog : AppLangResourceKind.ApprovedCommandLog;
            ctx.Session.LogAgentAction(AppLangResources.Format(log, trace.ToolName, trace.Status));
            if (began)
            {
                await ctx.Conversation.Records.ExecutionFinishedAsync(trace.Status, submitted, completed);
            }
        }

        void AuthorizeSubmission()
        {
            ctx.EnsureCurrent();
            if (ctx.Authorization.Mode == AgentAccessMode.ReadOnly)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
            }
            submitted = true;
        }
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

    private async Task RunTurnAsync(AgentConversation conversation, long? connectionId, AgentAuthorization authorization, AiSettings settings, AgentChatMessage assistantMessage, ChatMessage message, CancellationToken externalCt)
    {
        await Dispatcher.UIThread.Resume();
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = turnCts.Token;
        var context = new AgentTurnContext(conversation, assistantMessage, connectionId, authorization, settings, ct);
        List<ApprovalCommand>? approvals = null;
        var previousContext = _turnContext.Value;
        var completed = false;
        conversation.RegisterAgentTurn(turnCts);
        // 最后一项决定已移除卡片。即使在续接调度期间取消，也必须归还该批租约。
        var resuming = message.Contents.FirstOrDefault() is ToolApprovalResponseContent;
        var lease = resuming ? conversation.TakeApprovalLease() : null;
        try
        {
            // 在 UI 调度和登记期间可能已换连接、配置或权限。后续失效由会话取消本轮。
            context.EnsureCurrent();
            if (resuming)
            {
                if (lease is null || !lease.Matches(settings))
                {
                    throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
                }
            }
            else
            {
                lease = RentClient(settings);
            }
            var options = new ChatClientAgentRunOptions(AiRequestPolicy.Options(settings));
            var allowTools = conversation.HasTarget && settings.Capabilities.Tools != false;
            var agent = lease.GetAgent(allowTools ? authorization.Mode : null, CreateAgent);
            var agentSession = conversation.AgentSession ?? await agent.CreateSessionAsync(ct);
            ct.ThrowIfCancellationRequested();
            conversation.AgentSession = agentSession;
            // 工具沿本回合的异步上下文取目标，不读取界面当前选中的会话。
            _turnContext.Value = context;

            // 大输出续接时 SDK 会同步拼装请求。每个回合只调度一次，分片直接推入线程安全的流，
            // 只有审批记录与工具状态回到 UI 更新。AsyncLocal 随执行上下文保留原会话。
            await Task.Run(async () =>
            {
                await foreach (var update in agent.RunStreamingAsync([message], agentSession, options, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextContent text when text.Text.IsNotEmpty():
                                assistantMessage.AppendDelta(text.Text);
                                break;

                            case ToolApprovalRequestContent approval:
                                await Dispatcher.UIThread.Resume();
                                context.EnsureCurrent();
                                if (authorization.Mode != AgentAccessMode.Standard || approval.ToolCall is not FunctionCallContent { Name: "exec_shell_command" } fnCall)
                                {
                                    throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
                                }
                                var toolName = fnCall.Name;
                                var (cmdPreview, reason) = ExtractShellCommandArgs(fnCall);
                                var risk = ClassifyRisk(cmdPreview);

                                var trace = assistantMessage.RecordToolCall(
                                    toolName,
                                    SummarizeCommand(cmdPreview),
                                    AppLangResources.Format(AppLangResourceKind.AwaitingApproval, AppLangResources.Get(risk)));
                                approvals ??= [];
                                approvals.Add(new ApprovalCommand(approval, toolName, cmdPreview, reason, risk, trace));
                                conversation.LogAgentAction(AppLangResources.Format(AppLangResourceKind.AwaitingApprovalLog, toolName, AppLangResources.Get(risk)));
                                break;
                        }
                    }
                }
            }, ct);
            context.EnsureCurrent();
            if (message.Contents is [.., DataContent])
            {
                conversation.RecordImageHistory(agentSession);
            }
            completed = approvals is null;
            if (approvals is not null)
            {
                conversation.PublishApproval(new PendingApprovalItem(conversation, connectionId, authorization, approvals), lease);
                lease = null;
            }
        }
        catch when (approvals is not null)
        {
            foreach (var command in approvals)
            {
                command.Trace.Status = AppLangResources.Get(ct.IsCancellationRequested ? AppLangResourceKind.TurnCanceled : AppLangResourceKind.ToolFailed);
            }
            throw;
        }
        finally
        {
            _turnContext.Value = previousContext;
            lease?.Dispose();
            conversation.UnregisterAgentTurn(turnCts, completed);
        }
    }

    private ChatClientAgent CreateAgent(IChatClient client, AgentAccessMode? mode)
    {
        if (mode is null)
        {
            return new ChatClientAgent(client, instructions: AppLangResources.Get(AppLangResourceKind.AgentChatOnlyInstructions), name: "VesperOps");
        }

        // 客户端只负责协议。工具集合按模式构造，绝不在共享实例上切换审批开关。
        List<AITool> tools = [
            AIFunctionFactory.Create(ReadTerminalTailAsync, "read_terminal_tail"),
            AIFunctionFactory.Create(RunReadOnlyProbeAsync, "run_readonly_probe"),
            AIFunctionFactory.Create(RunHealthCheckAsync, "run_health_check"),
            AIFunctionFactory.Create(ReadRemoteFileAsync, "read_remote_file"),
        ];
        var policy = mode switch
        {
            AgentAccessMode.ReadOnly => AppLangResourceKind.AgentReadOnlyInstructions,
            AgentAccessMode.Standard => AppLangResourceKind.AgentStandardInstructions,
            AgentAccessMode.Full => AppLangResourceKind.AgentFullInstructions,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        if (mode != AgentAccessMode.ReadOnly)
        {
            var shell = AIFunctionFactory.Create(ExecShellCommandAsync, "exec_shell_command");
            tools.Add(mode == AgentAccessMode.Standard ? new ApprovalRequiredAIFunction(shell) : shell);
        }
        var instructions = AppLangResources.Format(AppLangResourceKind.AgentInstructions, AppLangResources.Get(policy));
        return new ChatClientAgent(client, instructions: instructions, name: "VesperOps", tools: tools);
    }

    [Description("Read recent terminal output from the current SSH session with secrets redacted.")]
    private async Task<string> ReadTerminalTailAsync(
        [Description("Number of recent lines to read. Prefer 40 to 120.")] int maxLines = 80, CancellationToken ct = default)
    {
        await Dispatcher.UIThread.Resume();
        var ctx = RequireTurnContext();
        var trace = ctx.AssistantMessage.RecordToolCall("read_terminal_tail", AppLangResources.Format(AppLangResourceKind.RecentTerminalLines, maxLines));
        try
        {
            ct.ThrowIfCancellationRequested();
            _sessionManager.AppendLog(ctx.Session.HostName, AppLangResources.Format(AppLangResourceKind.ReadTerminalToolLog, "read_terminal_tail", maxLines), LogLevel.Agent);
            var output = await Task.Run(() => ctx.Session.ReadTerminalTail(maxLines), ct);
            ct.ThrowIfCancellationRequested();
            trace.Status = AppLangResources.Get(AppLangResourceKind.ToolCompleted);
            return output;
        }
        catch
        {
            trace.Status = AppLangResources.Get(ct.IsCancellationRequested ? AppLangResourceKind.TurnCanceled : AppLangResourceKind.ToolFailed);
            throw;
        }
    }

    [Description("Run a predefined read-only check on the current SSH host without approval. " +
        "Only listed probeKind values are accepted.")]
    private async Task<string> RunReadOnlyProbeAsync(
        [Description("Read-only check: system_overview | cpu_and_load | memory_usage | disk_usage | top_processes | " +
            "listening_ports | network_interfaces | failed_services | service_status | service_logs | docker_ps | kernel_dmesg")]
        string probeKind,
        [Description("Required for service_status and service_logs: a systemd unit name such as nginx or ssh.service. " +
            "Use ASCII letters, digits, dots, underscores, hyphens, and @.")]
        string target = "",
        CancellationToken ct = default)
    {
        await Dispatcher.UIThread.Resume();
        var ctx = RequireTurnContext();
        var normalizedKind = (probeKind ?? string.Empty).Trim().ToLowerInvariant();
        var trimmedTarget = (target ?? string.Empty).Trim();

        return await ReadOnlyChecks.RunAsync(_sessionManager, ctx.Session, ctx.AssistantMessage, ctx.ConnectionId, normalizedKind, trimmedTarget, ct);
    }

    [Description("Run one health check of system overview, CPU and load, memory, disk and failed services. Returns ordered results for all five checks.")]
    private async Task<string> RunHealthCheckAsync(CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        var ctx = RequireTurnContext();
        return await ReadOnlyChecks.HealthAsync(_sessionManager, ctx.Session, ctx.AssistantMessage, ctx.ConnectionId, ct);
    }

    [Description("Read a remote configuration file or log over the current session's SFTP channel. " +
        "Limited to 128 KB with secrets redacted.")]
    private async Task<string> ReadRemoteFileAsync(
        [Description("Absolute remote file path, for example /etc/nginx/nginx.conf.")] string remotePath,
        CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        var ctx = RequireTurnContext();
        var trace = ctx.AssistantMessage.RecordToolCall("read_remote_file", remotePath);

        try
        {
            // 回合可能开始于指纹确认期。后来建立的文件通道不属于这个回合。
            ct.ThrowIfCancellationRequested();
            if (ctx.ConnectionId is not { } id || ctx.Session.InputConnectionId != id)
            {
                throw new InvalidOperationException(AppLangResources.Format(AppLangResourceKind.SessionSftpNotConnected, ctx.Session.HostName));
            }
            _sessionManager.AppendLog(ctx.Session.HostName, AppLangResources.Format(AppLangResourceKind.ReadFileLog, trace.ToolName), LogLevel.Agent);
            var content = await ctx.Session.ReadRemoteFileAsync(id, remotePath, ct);
            trace.Status = AppLangResources.Format(AppLangResourceKind.FileCharactersRead, content.Length);
            return content;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            trace.Status = AppLangResources.Get(AppLangResourceKind.TurnCanceled);
            throw;
        }
        catch (Exception ex)
        {
            trace.Status = AppLangResources.Get(AppLangResourceKind.ToolFailed);
            return AppLangResources.Format(AppLangResourceKind.FileReadFailed, SensitiveDataRedactor.Redact(ex.Message));
        }
    }
}
