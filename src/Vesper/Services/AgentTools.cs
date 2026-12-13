using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Extensions.AI;
using Vesper.Localization;
using Vesper.Models;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>每轮只发布当前绑定和任务阶段允许的工具。函数本身不捕获对话或连接。</summary>
internal static class AgentTools
{
    private static readonly AIFunction _terminal = AIFunctionFactory.Create(ReadTerminalTailAsync, "read_terminal_tail");
    private static readonly AIFunction _probe = AIFunctionFactory.Create(RunProbeAsync, "run_readonly_probe");
    private static readonly AIFunction _health = AIFunctionFactory.Create(HealthAsync, "run_health_check");
    private static readonly AIFunction _file = AIFunctionFactory.Create(ReadFileAsync, "read_remote_file");
    private static readonly AIFunction _command = AIFunctionFactory.Create(ExecuteAsync, "exec_shell_command");
    private static readonly AIFunction _review = new ApprovalRequiredAIFunction(_command);
    private static readonly AIFunction _reference = AIFunctionFactory.Create(ReadReferenceAsync, "read_skill_reference");

    internal static List<AITool> Build(AgentTurnContext context)
    {
        List<AITool> tools = [];
        if (!context.ToolsAllowed)
        {
            return tools;
        }
        if (context.Targets.Length != 0)
        {
            if (context.Targets.Any(t => t.Session.HasTerminal && t.Session.AgentTrusted))
            {
                tools.Add(_terminal);
            }
            tools.AddRange([_probe, _health, _file]);
            if (context.ShellAllowed)
            {
                tools.Add(context.Targets.Any(t => t.Access.Mode == AgentAccessMode.Standard) ? _review : _command);
            }
        }
        if (context.Conversation.Skills.HasReferences)
        {
            tools.Add(_reference);
        }
        foreach (var tool in context.External)
        {
            tools.Add(new ApprovalRequiredAIFunction(tool.CreateFunction(CallExternalAsync)));
        }
        return tools;
    }

    internal static string Instructions(AgentTurnContext context)
    {
        var plan = context.Conversation.Plan;
        var stage = plan.CurrentStage.Title;
        var instruction = AppLangResources.Format(WorkspaceStagePrompt, stage);
        if (context.Targets.Length != 0 && context.ToolsAllowed)
        {
            var policy = (context.ShellAllowed, context.Targets) switch
            {
                (false, _) => AgentReadOnlyInstructions,
                (true, [{ Access.Mode: AgentAccessMode.Full }]) => AgentFullInstructions,
                (true, [_]) => AgentStandardInstructions,
                _ => WorkspaceMixedPrompt,
            };
            var bindings = string.Join("\n", context.Targets.Select(t => $"{t.Binding.Key} · {SensitiveDataRedactor.Redact(t.Binding.DisplayName).Replace('\n', ' ').Replace('\r', ' ')} · {(context.ShellAllowed ? t.Binding.AccessLabel : AppLangResources.Get(ComposerReadOnly))}"));
            instruction = $"{AppLangResources.Format(AgentInstructions, AppLangResources.Get(policy))}\n{instruction}\n{AppLangResources.Get(WorkspaceTargetList)}\n{bindings}";
        }
        else
        {
            instruction = $"{AppLangResources.Get(AgentChatOnlyInstructions)}\n{instruction}";
        }
        return plan.IsMigration ? $"{instruction}\n{plan.Migration.Instructions}" : $"{instruction}\n{plan.Guidance}";
    }

    [Description("Read recent redacted output of a visible terminal. Set bindingId when several hosts are selected.")]
    private static Task<string> ReadTerminalTailAsync(int maxLines = 80, string? bindingId = null, CancellationToken ct = default)
    {
        return InspectAsync(bindingId, $"{_terminal.Name} {maxLines}", async (ctx, target, report) =>
        {
            if (!target.Session.HasTerminal || !target.Session.AgentTrusted)
            {
                throw new InvalidOperationException(AppLangResources.Get(ComposerNoOutput));
            }
            var trace = ctx.AssistantMessage.RecordToolCall(_terminal.Name, AppLangResources.Format(RecentTerminalLines, maxLines), host: target.Binding.DisplayName);
            ctx.Conversation.Manager.Sessions.AppendLog(target.Session.HostName, AppLangResources.Format(ReadTerminalToolLog, _terminal.Name, maxLines), LogLevel.Agent);
            var output = await Task.Run(() => target.Session.ReadTerminalTail(maxLines), ct);
            ctx.EnsureCurrent();
            trace.Status = AppLangResources.Get(ToolCompleted);
            report(output.HasValue());
            return output;
        }, ct);
    }

    [Description("Run a predefined check on one host. bindingId is mandatory with several hosts.")]
    private static Task<string> RunProbeAsync(
        [Description("system_overview, cpu_and_load, memory_usage, disk_usage, top_processes, listening_ports, network_interfaces, failed_services, service_status, service_logs, docker_ps or kernel_dmesg")] string probeKind,
        [Description("A service unit for service_status or service_logs.")] string target = "",
        string? bindingId = null, CancellationToken ct = default)
    {
        var kind = probeKind.Trim().ToLowerInvariant();
        var unit = target.Trim();
        var detail = unit.IsEmpty() ? kind : $"{kind} {unit}";
        return InspectAsync(bindingId, detail, (ctx, host, report) => ReadOnlyChecks.RunAsync(ctx.Conversation.Manager.Sessions, host.Session, ctx.AssistantMessage, host.ConnectionId, kind, unit, ct, report), ct);
    }

    [Description("Check overview, CPU, memory, disk and failed services on one host. Specify bindingId with several hosts.")]
    private static Task<string> HealthAsync(string? bindingId = null, CancellationToken ct = default)
    {
        return InspectAsync(bindingId, _health.Name, (ctx, host, report) => ReadOnlyChecks.HealthAsync(ctx.Conversation.Manager.Sessions, host.Session, ctx.AssistantMessage, host.ConnectionId, ct, report), ct);
    }

    [Description("Read up to 128 KiB of a redacted file over SFTP. Provide an absolute remotePath and bindingId with several hosts.")]
    private static Task<string> ReadFileAsync(string remotePath, string? bindingId = null, CancellationToken ct = default)
    {
        return InspectAsync(bindingId, $"{_file.Name} {remotePath}", async (ctx, target, report) =>
        {
            var trace = ctx.AssistantMessage.RecordToolCall(_file.Name, SensitiveDataRedactor.Redact(remotePath), host: target.Binding.DisplayName);
            if (target.ConnectionId is not { } id)
            {
                trace.Status = AppLangResources.Get(ToolFailed);
                throw new InvalidOperationException(AppLangResources.Format(SessionSftpNotConnected, target.Session.HostName));
            }
            ctx.Conversation.Manager.Sessions.AppendLog(target.Session.HostName, AppLangResources.Format(ReadFileLog, _file.Name), LogLevel.Agent);
            var content = await target.Session.ReadRemoteFileAsync(id, remotePath, ct);
            ctx.EnsureCurrent();
            trace.Status = AppLangResources.Format(FileCharactersRead, content.Length);
            report(content.HasValue());
            return content;
        }, ct);
    }

    [Description("Read a listed reference from a selected skill by name and relative path.")]
    private static async Task<string> ReadReferenceAsync(string skill, string path, CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        var context = OpsAgentService.CurrentTurn!;
        var evidence = await context.BeginAsync(null, skill, _reference.Name, WorkspaceReference, ct);
        try
        {
            var text = await context.Conversation.Skills.ReadReferenceAsync(skill, path, ct);
            context.EnsureCurrent();
            context.Finish(evidence, true, AppLangResources.Get(ToolCompleted));
            return text;
        }
        catch
        {
            context.Finish(evidence, false, AppLangResources.Get(ToolFailed));
            throw;
        }
    }

    [Description("Run a custom command under the selected host's policy. bindingId is required with multiple targets. For dependent changes, set dependsOn to the preceding call ID.")]
    private static async Task<string> ExecuteAsync(string command, string reason, string? bindingId = null, string? dependsOn = null, CancellationToken ct = default)
    {
        await Dispatcher.UIThread.Resume();
        var context = OpsAgentService.CurrentTurn!;
        if (!context.ShellAllowed || context.Resolve(bindingId) is not { } target || target.Access.Mode == AgentAccessMode.ReadOnly)
        {
            return AppLangResources.Get(WorkspaceDenied);
        }
        var automatic = target.Access.Mode == AgentAccessMode.Full;
        var summary = OpsAgentService.SummarizeCommand(command);
        var evidence = await context.BeginAsync(target, target.Binding.Summary, summary, automatic ? WorkspaceAuto : WorkspaceApproval, ct);
        var trace = context.AssistantMessage.RecordToolCall(_command.Name, summary, AppLangResources.Get(automatic ? AutomaticCommandRunning : ApprovedCommandRunning), target.Binding.DisplayName);
        var submitted = false;
        var completed = false;
        var began = false;
        var success = false;
        try
        {
            context.EnsureCurrent();
            if (target.ConnectionId is not { } id)
            {
                throw new InvalidOperationException(AppLangResources.Format(SessionNotConnected, target.Session.HostName));
            }
            var plan = context.Conversation.Plan;
            while (true)
            {
                // 排队和历史写入期间都可能暂停。退还名额后再等待用户，不占住同一端点的其他对话。
                await plan.WaitAsync(ct);
                context.EnsureCurrent();
                using var slot = await AgentCommandQueue.AcquireAsync(target.Session.Target, ct);
                context.EnsureCurrent();
                if (!began && !plan.Paused)
                {
                    await context.Conversation.Records.BeforeExecutionAsync();
                    began = true;
                }
                if (plan.Paused)
                {
                    continue;
                }
                context.EnsureCurrent();
                var (exitCode, stdout, stderr) = await target.Session.ExecuteRemoteCommandAsync(id, command, ct, () =>
                {
                    target.EnsureCurrent(context.Settings, ct);
                    if (context.Conversation.Authorization != context.Authorization || !context.ShellAllowed || context.Conversation.Plan.Paused)
                    {
                        throw new OperationCanceledException(ct);
                    }
                    submitted = true;
                });
                completed = true;
                success = exitCode == 0;
                trace.Status = AppLangResources.Format(CommandExecuted, exitCode);
                return string.Concat(trace.Status, "\nSTDOUT:\n", stdout, "\nSTDERR:\n", stderr);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            trace.Status = AppLangResources.Get(submitted ? CommandResultUnknown : TurnCanceled);
            throw;
        }
        catch (Exception ex)
        {
            trace.Status = AppLangResources.Get(submitted ? CommandResultUnknown : ToolFailed);
            return AppLangResources.Format(CommandExecutionFailed, SensitiveDataRedactor.Redact(ex.Message));
        }
        finally
        {
            context.Finish(evidence, success, trace.Status, submitted && !completed);
            target.Session.LogAgentAction(AppLangResources.Format(automatic ? AutomaticCommandLog : ApprovedCommandLog, trace.ToolName, trace.Status));
            if (began)
            {
                await context.Conversation.Records.ExecutionFinishedAsync($"{evidence.Source} · {evidence.Policy} · {trace.Status}", submitted, completed, target.Session.Target.Id);
            }
        }
    }

    private static async Task<string> InspectAsync(string? id, string detail, Func<AgentTurnContext, ToolTarget, Action<bool>, Task<string>> read, CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        var context = OpsAgentService.CurrentTurn!;
        var call = AgentTurnContext.Call;
        if (context.Resolve(id) is not { } target)
        {
            return AppLangResources.Get(WorkspaceScope);
        }
        // 比较前先按实际检查参数生成摘要。显示时的脱敏可能把两条不同路径折叠成相同文本。
        var check = new WorkCheck(call.Name, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(detail))));
        var evidence = await context.BeginAsync(target, target.Binding.Summary, detail, WorkspaceRead, ct, check: check);
        try
        {
            var ok = false;
            var output = await read(context, target, success => ok = success);
            context.EnsureCurrent();
            context.Finish(evidence, ok, AppLangResources.Get(ok ? ToolCompleted : ToolFailed));
            return output;
        }
        catch (OperationCanceledException)
        {
            context.Finish(evidence, false, AppLangResources.Get(TurnCanceled));
            throw;
        }
        catch (Exception ex)
        {
            context.Finish(evidence, false, AppLangResources.Get(ToolFailed));
            return AppLangResources.Format(FileReadFailed, SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private static async Task<string> CallExternalAsync(JsonElement arguments, CancellationToken ct)
    {
        await Dispatcher.UIThread.Resume();
        var context = OpsAgentService.CurrentTurn!;
        var tool = context.External.Single(t => t.Name == AgentTurnContext.Call.Name);
        var evidence = await context.BeginAsync(null, tool.ServiceName, tool.ToolName, WorkspaceApproval, ct, arguments);
        var trace = context.AssistantMessage.RecordToolCall(tool.ToolName, tool.ServiceName);
        var submitted = false;
        var completed = false;
        var recorded = false;
        try
        {
            await context.Conversation.Records.BeforeExecutionAsync();
            recorded = true;
            await context.Conversation.Plan.WaitAsync(ct);
            context.EnsureCurrent();
            submitted = true;
            var result = await tool.CallAsync(arguments, ct);
            completed = true;
            trace.Status = AppLangResources.Get(ToolCompleted);
            return result;
        }
        catch (McpToolRejectedException ex)
        {
            submitted = false;
            trace.Status = ex.Message;
            return trace.Status;
        }
        catch
        {
            trace.Status = AppLangResources.Get(submitted ? CommandResultUnknown : ToolFailed);
            throw;
        }
        finally
        {
            context.Finish(evidence, completed, trace.Status, submitted && !completed);
            if (recorded)
            {
                await context.Conversation.Records.ExecutionFinishedAsync($"{tool.ServiceName} · {tool.ToolName} · {trace.Status}", submitted, completed);
            }
        }
    }
}
