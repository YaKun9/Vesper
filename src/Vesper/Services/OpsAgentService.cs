using System.ClientModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using TKCode.Arc.Localization;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

public sealed record PendingApprovalItem(SshSessionService TargetSession, ToolApprovalRequestContent Request, string ToolName, string CommandPreview, string Reason, AppLangResourceKind RiskLevel);

/// <summary>
/// 运维 AI 代理编排服务：按 <c>(Endpoint, Model, ApiKey, Language)</c> 指纹维护共享的 <see cref="ChatClientAgent"/>，
/// 而将各标签页的对话上下文（<c>AgentSession</c>）与待审批项隔离保存在对应的 <see cref="SshSessionService"/> 上。
/// </summary>
/// <remarks>
/// <para>
/// <b>异步上下文透传</b>：底层 <see cref="ChatClientAgent"/> 在全部会话间复用，其注册的工具委托不接受会话参数；
/// 因此在每次 <c>RunTurnAsync</c> 内通过 <c>AsyncLocal&lt;TurnExecutionContext?&gt;</c>（<c>_turnContext</c>）绑定发起回合的
/// 目标会话与流式消息对象，保证用户中途切换标签页时工具仍作用于原会话，绝不读取界面当前选中项。
/// </para>
/// <para>
/// <b>工具安全边界</b>：<c>read_terminal_tail</c>（脱敏尾部）、<c>read_remote_file</c>（SFTP 128 KiB 上限 + 脱敏）与
/// <c>run_readonly_probe</c>（严格白名单映射，禁止拼接任意命令）免审执行；所有自定义或写操作命令统一经
/// <see cref="ApprovalRequiredAIFunction"/> 包装的 <c>exec_shell_command</c> 挂起等待人工确认，<c>ClassifyRisk</c>
/// 仅作高危视觉警示，绝不决定能否免审。
/// </para>
/// </remarks>
public sealed partial class OpsAgentService
{
    private static readonly AsyncLocal<TurnExecutionContext?> _turnContext = new();

    private readonly SessionManager _sessionManager;

    private ChatClientAgent? _agent;
    private (string Endpoint, string Model, string ApiKey, LanguageTag Language)? _configuredFingerprint;

    public OpsAgentService(SessionManager sessionManager)
    {
        _sessionManager = sessionManager;
    }

    public void ResetAllSessions()
    {
        foreach (var session in _sessionManager.Sessions)
        {
            session.InvalidateAgentContext();
        }
    }

    public Task AskAsync(SshSessionService targetSession, AiSettings aiSettings, string userPrompt, AgentChatMessage assistantMessage, CancellationToken ct = default)
    {
        var message = new ChatMessage(ChatRole.User, userPrompt);
        return RunTurnAsync(targetSession, aiSettings, assistantMessage, [message], ct);
    }

    /// <summary>
    /// 恢复被 <see cref="ToolApprovalRequestContent"/> 挂起的工具调用回合。
    /// 必须通过引用相等校验 <paramref name="pending"/> 仍属于 <paramref name="targetSession"/> 且是其当前挂起项，
    /// 防止跨标签页串会话，或连接断开/重连作废上下文后误提交过期待审批项。
    /// </summary>
    public Task ResolveApprovalAsync(SshSessionService targetSession, AiSettings aiSettings, PendingApprovalItem pending, bool approved, AgentChatMessage assistantMessage, CancellationToken ct = default)
    {
        if (!ReferenceEquals(pending.TargetSession, targetSession) || !ReferenceEquals(pending, targetSession.PendingApproval))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.ApprovalExpired));
        }

        targetSession.PendingApproval = null;
        var response = pending.Request.CreateResponse(approved);
        return RunTurnAsync(targetSession, aiSettings, assistantMessage, [new ChatMessage(ChatRole.User, [response])], ct);
    }

    private static TurnExecutionContext RequireTurnContext()
    {
        return _turnContext.Value ?? throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.MissingAgentContext));
    }

    // 严格按白名单将只读探针映射为固定命令模板；含单元名参数的分支必须通过 SafeServiceUnitRegex，防止命令或选项注入。
    private static bool TryBuildProbeCommand(string probeKind, string target, out string command, out string error)
    {
        command = string.Empty;
        error = string.Empty;

        switch (probeKind)
        {
            case "system_overview":
                command = "uname -a && uptime && (cat /etc/os-release 2>/dev/null || true)";
                return true;
            case "cpu_and_load":
                command = "uptime && (lscpu 2>/dev/null | head -n 25 || nproc)";
                return true;
            case "memory_usage":
                command = "free -h && (cat /proc/meminfo 2>/dev/null | head -n 15 || true)";
                return true;
            case "disk_usage":
                command = "df -hT && df -i";
                return true;
            case "top_processes":
                command = "ps aux --sort=-%cpu | head -n 20 && echo '--- MEM ---' && ps aux --sort=-%mem | head -n 15";
                return true;
            case "listening_ports":
                command = "ss -tulpn 2>/dev/null || netstat -tulpn 2>/dev/null";
                return true;
            case "network_interfaces":
                command = "ip -brief addr 2>/dev/null && ip route 2>/dev/null";
                return true;
            case "failed_services":
                command = "systemctl --failed --no-pager";
                return true;
            case "docker_ps":
                command = "docker ps -a --format 'table {{.ID}}\t{{.Names}}\t{{.Image}}\t{{.Status}}\t{{.Ports}}'";
                return true;
            case "kernel_dmesg":
                command = "dmesg -T 2>/dev/null | tail -n 60 || dmesg | tail -n 60";
                return true;
            case "service_status":
            case "service_logs":
                if (string.IsNullOrEmpty(target) || !SafeServiceUnitRegex().IsMatch(target))
                {
                    error = AppLangResources.Get(AppLangResourceKind.InvalidProbeServiceUnit);
                    return false;
                }
                command = probeKind == "service_status" ? $"systemctl status --no-pager --lines=40 -- {target}" : $"journalctl -u {target} -n 80 --no-pager";
                return true;
            default:
                error = AppLangResources.Format(AppLangResourceKind.UnknownProbeKind, probeKind);
                return false;
        }
    }

    private static (string Command, string Reason) ExtractShellCommandArgs(FunctionCallContent? fnCall)
    {
        if (fnCall?.Arguments is { Count: > 0 } args)
        {
            var cmd = args.TryGetValue("command", out var c) && c is not null ? c.ToString() ?? string.Empty : string.Empty;
            var reason = args.TryGetValue("reason", out var r) && r is not null ? r.ToString() ?? string.Empty : string.Empty;
            if (!string.IsNullOrEmpty(cmd))
            {
                return (cmd, reason);
            }

            return (string.Join(", ", args.Select(kv => $"{kv.Key}={kv.Value}")), reason);
        }

        return (fnCall?.Name ?? AppLangResources.Get(AppLangResourceKind.UnknownOperation), string.Empty);
    }

    // 仅用于审批卡片的高危视觉标识；是否需要审批由 ApprovalRequiredAIFunction 统一强制，不依赖此分类。
    private static AppLangResourceKind ClassifyRisk(string command)
    {
        var isHighRisk = HighRiskRegex().IsMatch(command);
        return isHighRisk ? AppLangResourceKind.HighRisk : AppLangResourceKind.CommandRequiresApproval;
    }

    private static string SummarizeCommand(string command)
    {
        var lines = command.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            return string.Empty;
        }

        const int MaxFirstLineLength = 60;
        var first = lines[0].Length > MaxFirstLineLength ? $"{lines[0][..MaxFirstLineLength]}…" : lines[0];
        if (lines.Length == 1)
        {
            return first;
        }

        return AppLangResources.Format(AppLangResourceKind.CommandSummaryMoreLines, first, lines.Length - 1);
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_.@-]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex SafeServiceUnitRegex();

    [GeneratedRegex(@"(?i)\b(rm\s+-rf|mkfs|dd\s+if=|reboot|shutdown|poweroff|iptables\s+-F|chmod\s+777|DROP\s+DATABASE)\b", RegexOptions.Compiled)]
    private static partial Regex HighRiskRegex();

    private async Task RunTurnAsync(SshSessionService targetSession, AiSettings settings, AgentChatMessage assistantMessage, IEnumerable<ChatMessage> messages, CancellationToken externalCt)
    {
        await Dispatcher.UIThread.Resume();
        var agent = GetAgent(settings);
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var ct = turnCts.Token;
        PendingApprovalItem? pendingApproval = null;
        var previousContext = _turnContext.Value;
        targetSession.RegisterAgentTurn(turnCts);
        try
        {
            var agentSession = targetSession.AgentSession ?? await agent.CreateSessionAsync(ct);
            ct.ThrowIfCancellationRequested();
            targetSession.AgentSession = agentSession;
            // 工具沿本回合的异步上下文取目标，不读取界面当前选中的会话。
            _turnContext.Value = new TurnExecutionContext(targetSession, assistantMessage);

            await foreach (var update in agent.RunStreamingAsync(messages, agentSession, cancellationToken: ct))
            {
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextContent text when !string.IsNullOrEmpty(text.Text):
                            assistantMessage.AppendDelta(text.Text);
                            break;

                        case ToolApprovalRequestContent approval:
                            var fnCall = approval.ToolCall as FunctionCallContent;
                            var toolName = fnCall?.Name ?? "exec_shell_command";
                            var (cmdPreview, reason) = ExtractShellCommandArgs(fnCall);
                            var risk = ClassifyRisk(cmdPreview);

                            pendingApproval = new PendingApprovalItem(targetSession, approval, toolName, cmdPreview, reason, risk);

                            assistantMessage.RecordToolCall(
                                toolName,
                                SummarizeCommand(cmdPreview),
                                AppLangResources.Format(AppLangResourceKind.AwaitingApproval, AppLangResources.Get(risk)));
                            _sessionManager.AppendLog(targetSession.HostName, AppLangResources.Format(AppLangResourceKind.AwaitingApprovalLog, toolName, cmdPreview), LogLevel.Warning);
                            break;
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            targetSession.PendingApproval = pendingApproval;
        }
        finally
        {
            _turnContext.Value = previousContext;
            targetSession.UnregisterAgentTurn(turnCts);
        }
    }

    private ChatClientAgent GetAgent(AiSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiApiKeyRequired));
        }

        if (string.IsNullOrWhiteSpace(settings.Endpoint) || string.IsNullOrWhiteSpace(settings.Model))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiEndpointAndModelRequired));
        }

        var fingerprint = (Endpoint: settings.Endpoint.Trim(), Model: settings.Model.Trim(), ApiKey: settings.ApiKey.Trim(), Language: ArcLanguage.Current);
        if (_agent is null || _configuredFingerprint != fingerprint)
        {
            var openAi = new OpenAIClient(
                new ApiKeyCredential(fingerprint.ApiKey),
                new OpenAIClientOptions { Endpoint = new Uri(fingerprint.Endpoint) });

            var chatClient = openAi.GetChatClient(fingerprint.Model).AsIChatClient();

            AITool readTerminalTool = AIFunctionFactory.Create(ReadTerminalTailAsync, "read_terminal_tail");
            AITool readonlyProbeTool = AIFunctionFactory.Create(RunReadOnlyProbeAsync, "run_readonly_probe");
            AITool readFileTool = AIFunctionFactory.Create(ReadRemoteFileAsync, "read_remote_file");

            // 自定义命令一律经审批包装器；风险分级只用于展示，不决定能否免审。
            var execShellFunction = AIFunctionFactory.Create(ExecApprovedShellCommandAsync, "exec_shell_command");
            AITool execShellTool = new ApprovalRequiredAIFunction(execShellFunction);

            _agent = new ChatClientAgent(
                chatClient,
                instructions: AppLangResources.Get(AppLangResourceKind.AgentInstructions),
                name: "VesperOps",
                tools: [readTerminalTool, readonlyProbeTool, readFileTool, execShellTool]);

            // 仅替换回复语言时，保留对话上下文和待核准的工具调用。
            if (_configuredFingerprint is { } previous && (previous.Endpoint, previous.Model, previous.ApiKey) != (fingerprint.Endpoint, fingerprint.Model, fingerprint.ApiKey))
            {
                ResetAllSessions();
            }
            _configuredFingerprint = fingerprint;
        }

        return _agent;
    }

    [Description("Read recent terminal output from the current SSH session with secrets redacted.")]
    private async Task<string> ReadTerminalTailAsync(
        [Description("Number of recent lines to read. Prefer 40 to 120.")] int maxLines = 80)
    {
        await Dispatcher.UIThread.Resume();
        var ctx = RequireTurnContext();
        var trace = ctx.AssistantMessage.RecordToolCall("read_terminal_tail", AppLangResources.Format(AppLangResourceKind.RecentTerminalLines, maxLines));
        _sessionManager.AppendLog(ctx.Session.HostName, AppLangResources.Format(AppLangResourceKind.ReadTerminalToolLog, "read_terminal_tail", maxLines), LogLevel.Agent);

        var output = ctx.Session.ReadTerminalTail(maxLines);
        trace.Status = AppLangResources.Get(AppLangResourceKind.ToolCompleted);
        return output;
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

        if (!TryBuildProbeCommand(normalizedKind, trimmedTarget, out var command, out var validationError))
        {
            ctx.AssistantMessage.RecordToolCall("run_readonly_probe", $"{normalizedKind} ({trimmedTarget})", AppLangResources.Get(AppLangResourceKind.ToolRejectedArguments));
            return validationError;
        }

        var displayDetail = string.IsNullOrEmpty(trimmedTarget) ? normalizedKind : $"{normalizedKind}: {trimmedTarget}";
        var trace = ctx.AssistantMessage.RecordToolCall("run_readonly_probe", displayDetail);
        _sessionManager.AppendLog(ctx.Session.HostName, AppLangResources.Format(AppLangResourceKind.ReadOnlyProbeLog, displayDetail, command), LogLevel.Agent);

        try
        {
            var (exitCode, stdout, stderr) = await ctx.Session.ExecuteRemoteCommandAsync(command, ct);
            trace.Status = AppLangResources.Format(AppLangResourceKind.ToolExitCode, exitCode);
            return $"Probe: {displayDetail}\nCommand: {command}\nExitCode: {exitCode}\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            trace.Status = AppLangResources.Get(AppLangResourceKind.ToolFailed);
            return AppLangResources.Format(AppLangResourceKind.ProbeExecutionFailed, ex.Message);
        }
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
        _sessionManager.AppendLog(ctx.Session.HostName, AppLangResources.Format(AppLangResourceKind.ReadFileLog, remotePath), LogLevel.Agent);

        try
        {
            var content = await ctx.Session.ReadRemoteFileAsync(remotePath, ct);
            trace.Status = AppLangResources.Format(AppLangResourceKind.FileCharactersRead, content.Length);
            return content;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            trace.Status = AppLangResources.Get(AppLangResourceKind.ToolFailed);
            return AppLangResources.Format(AppLangResourceKind.FileReadFailed, ex.Message);
        }
    }

    [Description("Run a custom or state-changing shell command on the current SSH host after human approval.")]
    private async Task<string> ExecApprovedShellCommandAsync(
        [Description("Complete Linux shell command to run.")] string command,
        [Description("Briefly explain the command's purpose, scope of impact, and how to roll back.")] string reason,
        CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        var ctx = RequireTurnContext();
        var trace = ctx.AssistantMessage.RecordToolCall("exec_shell_command", SummarizeCommand(command), AppLangResources.Get(AppLangResourceKind.ApprovedCommandRunning));
        _sessionManager.AppendLog(ctx.Session.HostName, AppLangResources.Format(AppLangResourceKind.ApprovedCommandLog, command, reason), LogLevel.Warning);

        try
        {
            var (exitCode, stdout, stderr) = await ctx.Session.ExecuteRemoteCommandAsync(command, ct);
            trace.Status = AppLangResources.Format(AppLangResourceKind.CommandExecuted, exitCode);
            return $"{trace.Status}\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            trace.Status = AppLangResources.Get(AppLangResourceKind.ToolFailed);
            return AppLangResources.Format(AppLangResourceKind.CommandExecutionFailed, ex.Message);
        }
    }

    private sealed record TurnExecutionContext(SshSessionService Session, AgentChatMessage AssistantMessage);
}
