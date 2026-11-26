using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly OpsAgentService _agent;
    private List<HostProfile> _hosts;
    private HostProfile? _selectedHost;

    public SessionManager SessionManager { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredHosts))]
    private string _hostSearch = string.Empty;

    public IEnumerable<HostProfile> FilteredHosts
    {
        get
        {
            var search = HostSearch.Trim();
            return _hosts.Where(host =>
                host.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                host.Tag.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                host.Host.Contains(search, StringComparison.OrdinalIgnoreCase));
        }
    }

    [ObservableProperty]
    private string _agentPrompt = string.Empty;

    public MainViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        SessionManager = sessionManager;
        _agent = agent;

        _hosts = [.. AppSettings.Current.Hosts];
        _selectedHost = _hosts.FirstOrDefault();
        SessionManager.CreateSession(_selectedHost ?? new HostProfile(), activate: true);
    }

    internal HostEditorViewModel CreateHostEditor(HostProfile? host) =>
        new(this, host, host ?? new HostProfile { Name = $"服务器 {_hosts.Count + 1}" });

    internal GlobalSettingsViewModel CreateGlobalSettings() => new(SessionManager, _agent);

    internal bool SaveHost(HostProfile? original, HostProfile host)
    {
        var updated = _hosts.ToList();
        if (original is null)
        {
            updated.Add(host);
        }
        else
        {
            updated[updated.IndexOf(original)] = host;
        }

        if (!PersistHostsAndVault(updated))
        {
            return false;
        }

        _selectedHost = host;
        OnPropertyChanged(nameof(FilteredHosts));
        SessionManager.AppendLog(
            "Hosts",
            $"已保存主机与加密凭据：{host.Name} ({host.EndpointSummary})",
            LogLevel.Success);
        return true;
    }

    internal bool DeleteHost(HostProfile host)
    {
        if (!PersistHostsAndVault(_hosts.Where(saved => saved != host).ToList()))
        {
            return false;
        }

        if (_selectedHost == host)
        {
            _selectedHost = _hosts.FirstOrDefault();
        }

        OnPropertyChanged(nameof(FilteredHosts));
        SessionManager.AppendLog("Hosts", $"已删除主机：{host.Name}", LogLevel.Info);
        return true;
    }

    [RelayCommand]
    private Task QuickConnectHostAsync(HostProfile? host) =>
        host is null ? Task.CompletedTask : ConnectHostAsync(host, forceNewTab: false);

    internal async Task ConnectHostAsync(HostProfile host, bool forceNewTab)
    {
        _selectedHost = host;
        try
        {
            await SessionManager.ConnectHostAsync(host, forceNewTab);
        }
        catch (Exception)
        {
            // 连接异常已在 SshSessionService.ConnectAsync 内部写入终端与结构化日志。
        }
    }

    [RelayCommand]
    private void NewSessionTab()
    {
        var profile = _selectedHost ?? new HostProfile();
        SessionManager.CreateSession(profile, activate: true);
    }

    [RelayCommand]
    private void ClearLogs()
    {
        SessionManager.ClearLogs();
    }

    [RelayCommand]
    private async Task SendAgentPromptAsync()
    {
        var prompt = AgentPrompt.Trim();
        if (string.IsNullOrEmpty(prompt))
        {
            return;
        }

        var session = EnsureTargetSession();
        if (session.IsAgentBusy || session.HasPendingApproval)
        {
            return;
        }

        AgentPrompt = string.Empty;
        await ExecuteAgentTurnAsync(session, prompt);
    }

    [RelayCommand]
    private Task DiagnoseTerminalAsync()
    {
        var session = EnsureTargetSession();
        return ExecuteAgentTurnAsync(
            session,
            "请先调用 read_terminal_tail 查看当前会话终端最近输出，识别里面的报错或异常；如有必要可调用 run_readonly_probe 补充排查，最后给出清晰根因和最小化修复步骤。");
    }

    [RelayCommand]
    private Task QuickHealthCheckAsync()
    {
        var session = EnsureTargetSession();
        return ExecuteAgentTurnAsync(
            session,
            "请依次调用 run_readonly_probe（system_overview、cpu_and_load、memory_usage、disk_usage、failed_services）" +
            "对当前会话服务器做一次轻量健康检查，用简洁表格总结结果。");
    }

    [RelayCommand]
    private async Task ApprovePendingAsync()
    {
        var session = SessionManager.ActiveSession;
        if (session?.PendingApproval is not { } item || session.IsAgentBusy)
        {
            return;
        }

        await ResolveApprovalTurnAsync(session, item, approved: true);
    }

    [RelayCommand]
    private async Task RejectPendingAsync()
    {
        var session = SessionManager.ActiveSession;
        if (session?.PendingApproval is not { } item || session.IsAgentBusy)
        {
            return;
        }

        await ResolveApprovalTurnAsync(session, item, approved: false);
    }

    [RelayCommand]
    private void InjectPendingToTerminal()
    {
        var session = SessionManager.ActiveSession;
        if (session?.PendingApproval is not { } item)
        {
            return;
        }

        if (!session.IsConnected || item.CommandPreview.Any(char.IsControl))
        {
            SessionManager.AppendLog(session.HostName, "未注入：仅能向已连接终端填入不含控制字符的单行命令。", LogLevel.Warning);
            return;
        }

        session.SendText(item.CommandPreview);
        SessionManager.AppendLog(session.HostName, $"已将命令注入终端（未自动回车）：{item.CommandPreview}", LogLevel.Info);
    }

    [RelayCommand]
    private void ClearAgentChat()
    {
        var session = SessionManager.ActiveSession;
        if (session is null || session.IsAgentBusy)
        {
            return;
        }

        session.ResetChat(includeWelcome: true);
        SessionManager.AppendLog(session.HostName, "已重置当前会话的 AI 排障对话。", LogLevel.Info);
    }

    private SshSessionService EnsureTargetSession()
    {
        if (SessionManager.ActiveSession is { } active)
        {
            return active;
        }

        var profile = _selectedHost ?? new HostProfile();
        return SessionManager.CreateSession(profile, activate: true);
    }

    private async Task ExecuteAgentTurnAsync(SshSessionService session, string prompt)
    {
        if (session.IsAgentBusy || session.HasPendingApproval)
        {
            return;
        }

        session.IsAgentBusy = true;

        session.ChatMessages.Add(AgentChatMessage.CreateStatic(
            AgentMessageRole.User,
            "你",
            prompt));

        var assistantMessage = AgentChatMessage.CreateStreamingAssistant($"Vesper Ops Agent · {session.HostName}");
        session.ChatMessages.Add(assistantMessage);

        try
        {
            await _agent.AskAsync(
                session,
                AppSettings.Current.Ai,
                prompt,
                assistantMessage);
        }
        catch (OperationCanceledException)
        {
            assistantMessage.AppendDelta("\n\n> 本轮操作已取消。\n");
        }
        catch (Exception ex)
        {
            assistantMessage.AppendDelta($"\n\n> **执行失败**：{ex.Message}\n");
            SessionManager.AppendLog(session.HostName, $"Agent 调用失败：{ex.Message}", LogLevel.Error);
        }
        finally
        {
            assistantMessage.Complete();
            session.IsAgentBusy = false;
        }
    }

    private async Task ResolveApprovalTurnAsync(SshSessionService session, PendingApprovalItem item, bool approved)
    {
        session.IsAgentBusy = true;

        session.ChatMessages.Add(AgentChatMessage.CreateStatic(
            AgentMessageRole.Notice,
            "命令审批",
            approved
                ? $"> **已批准执行**：`{item.CommandPreview}`"
                : $"> **已拒绝执行**：`{item.CommandPreview}`"));

        var assistantMessage = AgentChatMessage.CreateStreamingAssistant($"Vesper Ops Agent · {session.HostName}");
        session.ChatMessages.Add(assistantMessage);

        try
        {
            await _agent.ResolveApprovalAsync(
                session,
                AppSettings.Current.Ai,
                item,
                approved,
                assistantMessage);
        }
        catch (OperationCanceledException)
        {
            assistantMessage.AppendDelta("\n\n> 本轮操作已取消。\n");
        }
        catch (Exception ex)
        {
            assistantMessage.AppendDelta($"\n\n> **审批恢复失败**：{ex.Message}\n");
            SessionManager.AppendLog(session.HostName, $"审批恢复失败：{ex.Message}", LogLevel.Error);
        }
        finally
        {
            assistantMessage.Complete();
            session.IsAgentBusy = false;
        }
    }

    private bool PersistHostsAndVault(List<HostProfile> hosts)
    {
        var previous = AppSettings.Current.Hosts;
        AppSettings.Current.Hosts = hosts;
        try
        {
            AppSettings.Current.Save();
            _hosts = hosts;
            return true;
        }
        catch (Exception ex)
        {
            AppSettings.Current.Hosts = previous;
            SessionManager.AppendLog("Settings", $"保存主机配置或加密凭据失败：{ex.Message}", LogLevel.Error);
            return false;
        }
    }
}
