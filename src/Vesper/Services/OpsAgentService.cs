using System.ClientModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using Vesper.Models;

namespace Vesper.Services;

public sealed record PendingApprovalItem(
    SshSessionService TargetSession,
    ToolApprovalRequestContent Request,
    string ToolName,
    string CommandPreview,
    string Reason,
    string RiskLevel);

public sealed partial class OpsAgentService
{
    private sealed record TurnExecutionContext(
        SshSessionService Session,
        AgentChatMessage AssistantMessage);

    private static readonly AsyncLocal<TurnExecutionContext?> s_turnContext = new();

    private readonly SessionManager _sessionManager;
    private ChatClientAgent? _agent;
    private string? _configuredFingerprint;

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

    public Task AskAsync(
        SshSessionService targetSession,
        AiSettings aiSettings,
        string userPrompt,
        AgentChatMessage assistantMessage,
        CancellationToken ct = default) =>
        RunTurnAsync(targetSession, aiSettings, assistantMessage, [new ChatMessage(ChatRole.User, userPrompt)], ct);

    public Task ResolveApprovalAsync(
        SshSessionService targetSession,
        AiSettings aiSettings,
        PendingApprovalItem pending,
        bool approved,
        AgentChatMessage assistantMessage,
        CancellationToken ct = default)
    {
        if (!ReferenceEquals(pending.TargetSession, targetSession) || !ReferenceEquals(pending, targetSession.PendingApproval))
        {
            throw new InvalidOperationException("此审批已失效或不属于当前会话。");
        }

        targetSession.PendingApproval = null;
        var response = pending.Request.CreateResponse(approved);
        return RunTurnAsync(targetSession, aiSettings, assistantMessage, [new ChatMessage(ChatRole.User, [response])], ct);
    }

    private async Task RunTurnAsync(
        SshSessionService targetSession,
        AiSettings settings,
        AgentChatMessage assistantMessage,
        IEnumerable<ChatMessage> messages,
        CancellationToken externalCt)
    {
        var agent = GetAgent(settings);
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(targetSession.AgentCancellation, externalCt);
        var ct = turnCts.Token;
        var agentSession = targetSession.AgentSession ?? await agent.CreateSessionAsync(ct);
        ct.ThrowIfCancellationRequested();
        targetSession.AgentSession = agentSession;

        PendingApprovalItem? pendingApproval = null;
        var previousContext = s_turnContext.Value;
        s_turnContext.Value = new TurnExecutionContext(targetSession, assistantMessage);

        try
        {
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

                            pendingApproval = new PendingApprovalItem(
                                targetSession,
                                approval,
                                toolName,
                                cmdPreview,
                                reason,
                                risk);

                            assistantMessage.RecordToolCall(toolName, cmdPreview, $"等待人工审批 ({risk})");
                            _sessionManager.AppendLog(
                                targetSession.HostName,
                                $"[Agent 等待审批] {toolName}: {cmdPreview}",
                                LogLevel.Warning);
                            break;
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            targetSession.PendingApproval = pendingApproval;
        }
        finally
        {
            s_turnContext.Value = previousContext;
        }
    }

    private ChatClientAgent GetAgent(AiSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("请先在底部「AI 设置」中填写 API Key（支持 OpenAI / DeepSeek / Ollama 兼容接口）。");
        }

        if (string.IsNullOrWhiteSpace(settings.Endpoint) || string.IsNullOrWhiteSpace(settings.Model))
        {
            throw new InvalidOperationException("请先填写完整的 AI Endpoint 和 Model 名称。");
        }

        var fingerprint = $"{settings.Endpoint.Trim()}|{settings.Model.Trim()}|{settings.ApiKey.Trim()}";
        if (_agent is null || _configuredFingerprint != fingerprint)
        {
            var openAi = new OpenAIClient(
                new ApiKeyCredential(settings.ApiKey.Trim()),
                new OpenAIClientOptions { Endpoint = new Uri(settings.Endpoint.Trim()) });

            IChatClient chatClient = openAi.GetChatClient(settings.Model.Trim()).AsIChatClient();

            AITool readTerminalTool = AIFunctionFactory.Create(ReadTerminalTail, "read_terminal_tail");
            AITool readonlyProbeTool = AIFunctionFactory.Create(RunReadOnlyProbeAsync, "run_readonly_probe");
            AITool readFileTool = AIFunctionFactory.Create(ReadRemoteFileAsync, "read_remote_file");

            AITool execShellTool = new ApprovalRequiredAIFunction(
                AIFunctionFactory.Create(ExecApprovedShellCommandAsync, "exec_shell_command"));

            _agent = new ChatClientAgent(
                chatClient,
                instructions:
                    "你是 Vesper 内置的资深 Linux 运维与排障 Agent。回答一律使用简洁中文，Markdown 排版。\n" +
                    "工作原则：\n" +
                    "1. 排查问题时，优先自动调用 read_terminal_tail、run_readonly_probe（预置只读探针白名单）或 read_remote_file 收集事实，不要盲猜。\n" +
                    "2. run_readonly_probe 仅支持预定义的 probeKind 白名单；当需要执行白名单之外的自定义 Shell 命令或对服务器做任何变更时，必须调用 exec_shell_command（系统会自动弹出审批卡片由用户确认），并在 reason 中写清命令目的、影响范围与回滚方式。",
                name: "VesperOps",
                tools: [readTerminalTool, readonlyProbeTool, readFileTool, execShellTool]);

            _configuredFingerprint = fingerprint;
            ResetAllSessions();
        }

        return _agent;
    }

    private static TurnExecutionContext RequireTurnContext() =>
        s_turnContext.Value ?? throw new InvalidOperationException("缺少当前会话的 Agent 执行上下文。");

    [Description("读取当前 SSH 会话终端屏幕上最近的输出内容（已自动脱敏）。")]
    private string ReadTerminalTail(
        [Description("要读取的最近行数，建议 40 到 120 之间。")] int maxLines = 80)
    {
        var ctx = RequireTurnContext();
        var trace = ctx.AssistantMessage.RecordToolCall("read_terminal_tail", $"最近 {maxLines} 行");
        _sessionManager.AppendLog(ctx.Session.HostName, $"[Agent 工具] read_terminal_tail ({maxLines} 行)", LogLevel.Agent);

        var output = ctx.Session.ReadTerminalTail(maxLines);
        trace.Status = "完成";
        return output;
    }

    [Description("在当前 SSH 会话远端服务器执行预置的免审批只读探针。仅接受白名单内的 probeKind，绝不执行任意自由格式命令。")]
    private async Task<string> RunReadOnlyProbeAsync(
        [Description("只读探针类型，可选值：system_overview | cpu_and_load | memory_usage | disk_usage | top_processes | listening_ports | network_interfaces | failed_services | service_status | service_logs | docker_ps | kernel_dmesg")]
        string probeKind,
        [Description("仅当 probeKind 为 service_status 或 service_logs 时必填：systemd 服务单元名称（仅限字母、数字、点、下划线、连字符、@，例如 nginx 或 ssh.service）")]
        string target = "",
        CancellationToken ct = default)
    {
        var ctx = RequireTurnContext();
        var normalizedKind = (probeKind ?? string.Empty).Trim().ToLowerInvariant();
        var trimmedTarget = (target ?? string.Empty).Trim();

        if (!TryBuildProbeCommand(normalizedKind, trimmedTarget, out var command, out var validationError))
        {
            var rejectedTrace = ctx.AssistantMessage.RecordToolCall("run_readonly_probe", $"{normalizedKind} ({trimmedTarget})", "参数拒绝");
            return validationError;
        }

        var displayDetail = string.IsNullOrEmpty(trimmedTarget) ? normalizedKind : $"{normalizedKind}: {trimmedTarget}";
        var trace = ctx.AssistantMessage.RecordToolCall("run_readonly_probe", displayDetail);
        _sessionManager.AppendLog(ctx.Session.HostName, $"[Agent 只读探针] {displayDetail} -> {command}", LogLevel.Agent);

        try
        {
            var (exitCode, stdout, stderr) = await ctx.Session.ExecuteRemoteCommandAsync(command, ct);
            trace.Status = $"Exit {exitCode}";
            return $"Probe: {displayDetail}\nCommand: {command}\nExitCode: {exitCode}\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            trace.Status = "失败";
            return $"探针执行失败：{ex.Message}";
        }
    }

    [Description("通过当前 SSH 会话的 SFTP 通道读取远端配置文件或日志文本内容（限 128KB，自动脱敏）。")]
    private async Task<string> ReadRemoteFileAsync(
        [Description("远端文件绝对路径，例如 /etc/nginx/nginx.conf")] string remotePath,
        CancellationToken ct)
    {
        var ctx = RequireTurnContext();
        var trace = ctx.AssistantMessage.RecordToolCall("read_remote_file", remotePath);
        _sessionManager.AppendLog(ctx.Session.HostName, $"[Agent 读取文件] {remotePath}", LogLevel.Agent);

        try
        {
            var content = await ctx.Session.ReadRemoteFileAsync(remotePath, ct);
            trace.Status = $"已读 {content.Length} 字符";
            return content;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            trace.Status = "失败";
            return $"读取文件失败：{ex.Message}";
        }
    }

    [Description("在当前 SSH 会话远端服务器执行自定义或会修改系统状态的 Shell 命令（如自定义排查脚本、重启服务、修改配置、清理文件）。调用前强制经过人工审批。")]
    private async Task<string> ExecApprovedShellCommandAsync(
        [Description("要执行的完整 Linux Shell 命令")] string command,
        [Description("简短说明执行该命令的目的、影响范围与回滚方式")] string reason,
        CancellationToken ct)
    {
        var ctx = RequireTurnContext();
        var trace = ctx.AssistantMessage.RecordToolCall("exec_shell_command", command, "已批准，执行中");
        _sessionManager.AppendLog(ctx.Session.HostName, $"[已批准执行命令] {command} ({reason})", LogLevel.Warning);

        try
        {
            var (exitCode, stdout, stderr) = await ctx.Session.ExecuteRemoteCommandAsync(command, ct);
            trace.Status = $"已执行 (Exit {exitCode})";
            return $"已执行（ExitCode: {exitCode}）\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            trace.Status = "执行异常";
            return $"命令执行失败：{ex.Message}";
        }
    }

    private static bool TryBuildProbeCommand(
        string probeKind,
        string target,
        out string command,
        out string error)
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
                    error = "拒绝执行：service_status / service_logs 的 target 必须为合法的 systemd 服务单元标识符（仅允许字母、数字、.、_、-、@，长度 1..64）。如需执行复杂自定义命令，请调用 exec_shell_command 申请人工审批。";
                    return false;
                }
                command = probeKind == "service_status"
                    ? $"systemctl status --no-pager --lines=40 -- {target}"
                    : $"journalctl -u {target} -n 80 --no-pager";
                return true;
            default:
                error = $"未知的只读探针类型 '{probeKind}'。可选白名单为：system_overview, cpu_and_load, memory_usage, disk_usage, top_processes, listening_ports, network_interfaces, failed_services, service_status, service_logs, docker_ps, kernel_dmesg。如需执行其他自由格式命令，请调用 exec_shell_command 申请人工审批。";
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

        return (fnCall?.Name ?? "(未知操作)", string.Empty);
    }

    private static string ClassifyRisk(string command)
    {
        return HighRiskRegex().IsMatch(command) ? "高危" : "需审批命令";
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_.@-]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex SafeServiceUnitRegex();

    [GeneratedRegex(@"(?i)\b(rm\s+-rf|mkfs|dd\s+if=|reboot|shutdown|poweroff|iptables\s+-F|chmod\s+777|DROP\s+DATABASE)\b", RegexOptions.Compiled)]
    private static partial Regex HighRiskRegex();
}
