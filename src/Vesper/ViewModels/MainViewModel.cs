using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly OpsAgentService _agent;

    public SessionManager SessionManager { get; }

    public ObservableCollection<HostProfile> Hosts { get; } = [];

    [ObservableProperty]
    private HostProfile? _selectedHost;

    [ObservableProperty]
    private string _editName = "新服务器";

    [ObservableProperty]
    private string _editTag = "Dev";

    [ObservableProperty]
    private string _editHost = "127.0.0.1";

    [ObservableProperty]
    private string _editPort = "22";

    [ObservableProperty]
    private string _editUsername = "root";

    [ObservableProperty]
    private string _editPassword = string.Empty;

    [ObservableProperty]
    private string _editPrivateKeyPath = string.Empty;

    [ObservableProperty]
    private string _aiEndpoint = string.Empty;

    [ObservableProperty]
    private string _aiModel = string.Empty;

    [ObservableProperty]
    private string _aiApiKey = string.Empty;

    [ObservableProperty]
    private string _agentPrompt = string.Empty;

    public MainViewModel(SessionManager sessionManager, OpsAgentService agent)
    {
        SessionManager = sessionManager;
        _agent = agent;

        var settings = AppSettings.Current;
        foreach (var h in settings.Hosts)
        {
            Hosts.Add(h);
        }

        SelectedHost = Hosts.FirstOrDefault();
        AiEndpoint = settings.Ai.Endpoint;
        AiModel = settings.Ai.Model;
        AiApiKey = settings.Ai.ApiKey;

        // 启动时默认打开首个主机的终端会话标签页
        var initialHost = SelectedHost ?? new HostProfile();
        SessionManager.CreateSession(initialHost, activate: true);
    }

    partial void OnSelectedHostChanged(HostProfile? value)
    {
        if (value is null)
        {
            return;
        }

        EditName = value.Name;
        EditTag = string.IsNullOrWhiteSpace(value.Tag) ? "Dev" : value.Tag;
        EditHost = value.Host;
        EditPort = value.Port.ToString();
        EditUsername = value.Username;
        EditPassword = value.Password;
        EditPrivateKeyPath = value.PrivateKeyPath;
    }

    [RelayCommand]
    private void SelectHost(HostProfile? host)
    {
        if (host is not null)
        {
            SelectedHost = host;
        }
    }

    [RelayCommand]
    private async Task QuickConnectHostAsync(HostProfile? host)
    {
        if (host is null)
        {
            return;
        }

        SelectedHost = host;
        try
        {
            await SessionManager.ConnectHostAsync(host, forceNewTab: false);
        }
        catch (Exception)
        {
            // 连接异常已在 SshSessionService.ConnectAsync 内部写入终端 ANSI 屏幕与结构化运维日志。
        }
    }

    [RelayCommand]
    private void NewHost()
    {
        var host = new HostProfile
        {
            Name = $"服务器 {Hosts.Count + 1}",
            Host = "127.0.0.1",
            Port = 22,
            Username = "root",
            Tag = "Dev"
        };
        if (PersistHostsAndVault([.. Hosts, host]))
        {
            Hosts.Add(host);
            SelectedHost = host;
        }
    }

    [RelayCommand]
    private void SaveHost() => SaveEditedHost();

    private HostProfile? SaveEditedHost()
    {
        if (!int.TryParse(EditPort, out var port) || port is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(EditHost) || string.IsNullOrWhiteSpace(EditUsername))
        {
            SessionManager.AppendLog("Hosts", "未保存：请填写主机地址、用户名和 1 到 65535 之间的端口。", LogLevel.Error);
            return null;
        }

        var host = SelectedHost?.Clone() ?? new HostProfile();
        host.Name = string.IsNullOrWhiteSpace(EditName) ? EditHost.Trim() : EditName.Trim();
        host.Tag = string.IsNullOrWhiteSpace(EditTag) ? "SSH" : EditTag.Trim();
        host.Host = EditHost.Trim();
        host.Port = port;
        host.Username = EditUsername.Trim();
        host.Password = EditPassword;
        host.PrivateKeyPath = EditPrivateKeyPath.Trim();

        var updated = Hosts.ToList();
        var index = SelectedHost is null ? -1 : Hosts.IndexOf(SelectedHost);
        if (index < 0)
        {
            updated.Add(host);
        }
        else
        {
            updated[index] = host;
        }

        if (!PersistHostsAndVault(updated))
        {
            return null;
        }

        if (index < 0)
        {
            Hosts.Add(host);
        }
        else
        {
            Hosts[index] = host;
        }
        SelectedHost = host;
        SessionManager.AppendLog("Hosts", $"已保存主机与加密凭据：{host.Name} ({host.EndpointSummary})", LogLevel.Success);
        return host;
    }

    [RelayCommand]
    private void DeleteHost()
    {
        if (SelectedHost is not { } removed || !PersistHostsAndVault(Hosts.Where(h => h != removed).ToList()))
        {
            return;
        }

        Hosts.Remove(removed);
        SelectedHost = Hosts.FirstOrDefault();
        SessionManager.AppendLog("Hosts", $"已删除主机：{removed.Name}", LogLevel.Info);
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (SaveEditedHost() is not { } host)
        {
            return;
        }

        try
        {
            await SessionManager.ConnectHostAsync(host, forceNewTab: false);
        }
        catch (Exception)
        {
            // 连接异常已在 SshSessionService 内部写入终端与结构化日志
        }
    }

    [RelayCommand]
    private async Task OpenNewSessionAndConnectAsync()
    {
        if (SaveEditedHost() is not { } host)
        {
            return;
        }

        try
        {
            await SessionManager.ConnectHostAsync(host, forceNewTab: true);
        }
        catch (Exception)
        {
            // 连接异常已在 SshSessionService.ConnectAsync 内部写入终端 ANSI 屏幕与结构化运维日志。
        }
    }

    [RelayCommand]
    private void NewSessionTab()
    {
        var profile = SelectedHost ?? Hosts.FirstOrDefault() ?? new HostProfile();
        SessionManager.CreateSession(profile, activate: true);
    }

    [RelayCommand]
    private void DisconnectActive()
    {
        SessionManager.ActiveSession?.Disconnect();
    }

    [RelayCommand]
    private void ClearLogs()
    {
        SessionManager.ClearLogs();
    }

    [RelayCommand]
    private void SaveAiSettings()
    {
        if (TryPersistAiSettings())
        {
            _agent.ResetAllSessions();
        }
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
            "请依次调用 run_readonly_probe（system_overview、cpu_and_load、memory_usage、disk_usage、failed_services）对当前会话服务器做一次轻量健康检查，用简洁表格总结结果。");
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

        var profile = SelectedHost ?? Hosts.FirstOrDefault() ?? new HostProfile();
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
            return true;
        }
        catch (Exception ex)
        {
            AppSettings.Current.Hosts = previous;
            SessionManager.AppendLog("Settings", $"保存主机配置或加密凭据失败：{ex.Message}", LogLevel.Error);
            return false;
        }
    }

    private bool TryPersistAiSettings()
    {
        var settings = AppSettings.Current;
        var previous = settings.Ai;
        settings.Ai = new AiSettings { Endpoint = AiEndpoint.Trim(), Model = AiModel.Trim(), ApiKey = AiApiKey.Trim() };
        try
        {
            AppSettings.Current.Save();
            SessionManager.AppendLog("AI", $"已保存 AI 配置与加密密钥：{AiModel} @ {AiEndpoint}", LogLevel.Success);
            return true;
        }
        catch (Exception ex)
        {
            settings.Ai = previous;
            SessionManager.AppendLog("Settings", $"保存 AI 配置或加密密钥失败：{ex.Message}", LogLevel.Error);
            return false;
        }
    }
}
