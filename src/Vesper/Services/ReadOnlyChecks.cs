using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Vesper.Localization;
using Vesper.Models;

namespace Vesper.Services;

internal static partial class ReadOnlyChecks
{
    private static readonly string[] _healthChecks = ["system_overview", "cpu_and_load", "memory_usage", "disk_usage", "failed_services"];

    internal static string DisplayName(string detail)
    {
        var separator = detail.IndexOf(':');
        var label = (separator < 0 ? detail : detail[..separator]) switch
        {
            "system_overview" => AppLangResourceKind.ChatOverview,
            "cpu_and_load" => AppLangResourceKind.ChatCpu,
            "memory_usage" => AppLangResourceKind.ChatMemory,
            "disk_usage" => AppLangResourceKind.ChatDisk,
            "top_processes" => AppLangResourceKind.ChatProcesses,
            "listening_ports" => AppLangResourceKind.ChatPorts,
            "network_interfaces" => AppLangResourceKind.ChatInterfaces,
            "failed_services" => AppLangResourceKind.ChatFailures,
            "service_status" => AppLangResourceKind.ChatService,
            "service_logs" => AppLangResourceKind.ChatServiceLogs,
            "docker_ps" => AppLangResourceKind.ChatContainers,
            "kernel_dmesg" => AppLangResourceKind.ChatKernel,
            _ => AppLangResourceKind.ChatProbe,
        };
        var name = AppLangResources.Get(label);
        return separator < 0 ? name : name + detail[separator..];
    }

    internal static async Task<string> RunAsync(SessionManager manager, SshSessionService session, AgentChatMessage message, long? connectionId, string kind, string target, CancellationToken ct, Action<bool>? reportSuccess = null)
    {
        if (!TryBuildProbeCommand(kind, target, out var command, out var error))
        {
            message.RecordToolCall("run_readonly_probe", $"{kind} ({target})", AppLangResources.Get(AppLangResourceKind.ToolRejectedArguments), session.HostName);
            return error;
        }

        var detail = target.IsEmpty() ? kind : $"{kind}: {target}";
        var report = await ExecuteAsync(manager, session, message, connectionId, detail, command, ct);
        reportSuccess?.Invoke(report.ExitCode == 0);
        if (report.ExitCode is null)
        {
            return report.Error;
        }
        return $"Probe: {detail}\nCommand: {command}\nExitCode: {report.ExitCode}\nSTDOUT:\n{report.Output}\nSTDERR:\n{report.Error}";
    }

    internal static async Task<string> HealthAsync(SessionManager manager, SshSessionService session, AgentChatMessage message, long? connectionId, CancellationToken ct, Action<bool>? reportSuccess = null)
    {
        ct.ThrowIfCancellationRequested();
        if (connectionId is null || session.AgentConnectionId != connectionId)
        {
            return AppLangResources.Format(AppLangResourceKind.SessionNotConnected, SensitiveDataRedactor.Redact(session.HostName));
        }

        // 两条只读通道一组。按声明顺序创建记录，按下标收结果，不依赖完成顺序。
        var reports = new ProbeReport[_healthChecks.Length];
        for (var i = 0; i < reports.Length; i += 2)
        {
            ct.ThrowIfCancellationRequested();
            if (OpsAgentService.CurrentTurn is { } turn)
            {
                await turn.Conversation.Plan.WaitAsync(ct);
                turn.EnsureCurrent();
            }
            var first = CheckAsync(i);
            if (i + 1 < reports.Length)
            {
                await Task.WhenAll(first, CheckAsync(i + 1));
            }
            else
            {
                await first;
            }
        }
        ct.ThrowIfCancellationRequested();
        reportSuccess?.Invoke(reports.All(item => item.ExitCode == 0));
        return JsonSerializer.Serialize(reports, ProbeJsonContext.Default.ProbeReportArray);

        async Task CheckAsync(int index)
        {
            var kind = _healthChecks[index];
            if (!TryBuildProbeCommand(kind, string.Empty, out var command, out var error))
            {
                throw new InvalidOperationException(error);
            }
            reports[index] = await ExecuteAsync(manager, session, message, connectionId, kind, command, ct);
        }
    }

    internal static bool IsServiceUnit(string target) => SafeServiceUnitRegex().IsMatch(target);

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
                if (!IsServiceUnit(target))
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

    [GeneratedRegex(@"\A[a-zA-Z0-9_.@-]{1,64}\z", RegexOptions.Compiled)]
    private static partial Regex SafeServiceUnitRegex();

    private static async Task<ProbeReport> ExecuteAsync(SessionManager manager, SshSessionService session, AgentChatMessage message, long? connectionId, string detail, string command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (connectionId is not { } id || id != session.AgentConnectionId)
        {
            return new ProbeReport(detail, null, string.Empty, AppLangResources.Format(AppLangResourceKind.SessionNotConnected, SensitiveDataRedactor.Redact(session.HostName)), 0);
        }
        var trace = message.RecordToolCall("run_readonly_probe", detail, host: session.HostName);
        var start = Stopwatch.GetTimestamp();
        try
        {
            ct.ThrowIfCancellationRequested();
            manager.AppendLog(session.HostName, AppLangResources.Format(AppLangResourceKind.ReadOnlyProbeLog, detail, command), LogLevel.Agent);
            var (exitCode, stdout, stderr) = await session.ExecuteRemoteCommandAsync(id, command, ct);
            trace.Checked = exitCode == 0;
            trace.Status = AppLangResources.Format(AppLangResourceKind.ToolExitCode, exitCode);
            return new ProbeReport(detail, exitCode, stdout, stderr, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            trace.Status = AppLangResources.Get(AppLangResourceKind.TurnCanceled);
            throw;
        }
        catch (Exception ex)
        {
            trace.Status = AppLangResources.Get(AppLangResourceKind.ToolFailed);
            var error = AppLangResources.Format(AppLangResourceKind.ProbeExecutionFailed, SensitiveDataRedactor.Redact(ex.Message));
            return new ProbeReport(detail, null, string.Empty, error, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }
}

internal sealed record ProbeReport(string Probe, int? ExitCode, string Output, string Error, long ElapsedMilliseconds);

[JsonSerializable(typeof(ProbeReport[]))]
internal sealed partial class ProbeJsonContext : JsonSerializerContext { }
