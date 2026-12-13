using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using StreamMark.Avalonia;
using Vesper.Localization;
using Vesper.Services;

namespace Vesper.Models;

public enum AiProtocol
{
    ChatCompletions,
    Responses,
    Messages,
}

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
    Agent,
}

public enum AgentMessageRole
{
    User,
    Assistant,
    Notice,
}

// 发送前冻结对话、主机绑定与模型服务的身份，异步返回后按原目标复核。
internal readonly record struct AgentDestination(Guid Conversation, Guid Binding, long Revision, long? Connection, AiModelRef? Model, long? ServiceRevision);

// 标签、筛选行、快连与批量操作共享目标判定。用户名、配置 Id 保持大小写敏感。
internal readonly record struct HostTarget(string Id, string Host, int Port, string Username)
{
    public bool Equals(HostTarget other) => Id == other.Id && Host.EqualsIgnoreCase(other.Host) && Port == other.Port && Username == other.Username;

    public override int GetHashCode() => HashCode.Combine(Id, StringComparer.OrdinalIgnoreCase.GetHashCode(Host), Port, Username);
}

public sealed class HostProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = AppLangResources.Get(AppLangResourceKind.DefaultHostName);
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "root";
    public bool AutoReconnect { get; set; }

    [JsonIgnore]
    public string Password { get; set; } = string.Empty;

    public string PrivateKeyPath { get; set; } = string.Empty;

    [JsonIgnore]
    public string PrivateKeyPassphrase { get; set; } = string.Empty;

    public string Tag { get; set; } = "Dev";

    public string Group
    {
        get;
        set => field = value.OrDefault(string.Empty);
    } = string.Empty;

    public string EndpointSummary => $"{Username}@{Host}:{Port}";

    [JsonIgnore]
    internal string LegacyCredential { get; set; } = string.Empty;

    internal HostTarget Target => new(Id, Host.Trim(), Port, Username.Trim());

    public bool HasSameTarget(HostProfile other) => Target == other.Target;

    public HostProfile Clone()
    {
        return new HostProfile
        {
            Id = Id,
            Name = Name,
            Host = Host,
            Port = Port,
            Username = Username,
            AutoReconnect = AutoReconnect,
            Password = Password,
            PrivateKeyPath = PrivateKeyPath,
            PrivateKeyPassphrase = PrivateKeyPassphrase,
            LegacyCredential = LegacyCredential,
            Tag = Tag,
            Group = Group,
        };
    }

    internal bool HasSameConfiguration(HostProfile other)
    {
        if (Id != other.Id || Name != other.Name || Tag != other.Tag || Group != other.Group)
        {
            return false;
        }
        if (Host != other.Host || Port != other.Port || Username != other.Username || AutoReconnect != other.AutoReconnect)
        {
            return false;
        }
        return Password == other.Password && PrivateKeyPath == other.PrivateKeyPath && PrivateKeyPassphrase == other.PrivateKeyPassphrase && LegacyCredential == other.LegacyCredential;
    }
}

public sealed class AiSettings
{
    public Guid ServiceId { get; init; } = Guid.NewGuid();
    public long Revision { get; init; } = 1;
    public string ServiceName { get; init; } = string.Empty;
    public string DisplayName { get => field.OrDefault(Model); init; } = string.Empty;
    public AiModelCapabilities Capabilities { get; init; } = new();
    public string? ReasoningEffort { get; set; }
    public AiModelRef Reference => new(ServiceId, Model);

    public AiProtocol Protocol
    {
        get;
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }
            field = value;
        }
    } = AiProtocol.ChatCompletions;

    public string Endpoint { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";

    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;
}

public sealed record LogEntry(string Timestamp, string Source, string Message, LogLevel Level = LogLevel.Info)
{
    public string Header => $"[{Timestamp}] [{Source}]";

    public bool IsSuccess => Level == LogLevel.Success;

    public bool IsWarning => Level == LogLevel.Warning;

    public bool IsError => Level == LogLevel.Error;

    public bool IsAgent => Level == LogLevel.Agent;
}

public sealed partial class AgentToolCallItem : ObservableObject
{
    public AgentToolCallItem(string toolName, string detail = "", string? status = null)
    {
        ToolName = toolName;
        Detail = detail;
        Status = status ?? AppLangResources.Get(AppLangResourceKind.ToolRunning);
    }

    public string ToolName { get; }
    public string Timestamp { get; } = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial bool Checked { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial string Detail { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial string Status { get; set; }

    public string DisplayText
    {
        get
        {
            // 外部工具保持服务提供的名称，不把同名的 MCP 调用标成内置操作。
            if (Host is null)
            {
                return Detail.IsBlank() ? $"{ToolName} · {Status}" : $"{Detail} · {ToolName} · {Status}";
            }

            var name = ToolName switch
            {
                "run_readonly_probe" => ReadOnlyChecks.DisplayName(Detail),
                "read_terminal_tail" => $"{AppLangResources.Get(AppLangResourceKind.ChatTerminal)} · {Detail}",
                "read_remote_file" => $"{AppLangResources.Get(AppLangResourceKind.ChatReadFile)} · {Detail}",
                "exec_shell_command" => $"{AppLangResources.Get(AppLangResourceKind.ChatRun)} · {Detail}",
                _ => ToolName,
            };
            return Checked ? $"{Host} · {name}" : $"{Host} · {name} · {Status}";
        }
    }

    internal string? Host { get; init; }
}

public sealed partial class AgentChatMessage : ObservableObject
{
    private MarkdownStream? _stream;
    private int _awaitingText;
    // 画面平滑播放可能晚于网络完成。普通问答保留本轮完整文字，不能拿尚未播完的文档落盘。
    private StringBuilder? _recording;

    private AgentChatMessage(AgentMessageRole role, string text, MarkdownStream? stream = null, string noticeDetail = "")
    {
        Role = role;
        Text = text;
        NoticeDetail = noticeDetail;
        _stream = stream;
        IsStreaming = stream is not null;
        _awaitingText = IsStreaming ? 1 : 0;
        stream?.Completed += StoreResponse;
    }

    public AgentMessageRole Role { get; }
    public string Text { get; private set; }
    public string Timestamp => CreatedUtc.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    // 每次创建消息行时只取一次。正在显示的行持有原流；已完成的历史仅保留原文，
    // 重新进入视口时同步解析，避免虚拟化面板先按空白行测量再反复调整滚动位置。
    public MarkdownStream? Stream
    {
        get
        {
            if (_stream is not null || Role != AgentMessageRole.Assistant)
            {
                return _stream;
            }
            var stream = TKCode.Arc.Markdown.DefaultServices.CreateStream();
            stream.Document.LoadNow(Text);
            return stream;
        }
    }

    public ObservableCollection<AgentToolCallItem> ToolCalls { get; } = [];

    public IReadOnlyList<AgentImage> Images { get; private init; } = [];
    [ObservableProperty]
    public partial bool CanRestore { get; internal set; }

    public bool IsUser => Role == AgentMessageRole.User;

    public PendingSend? Pending { get; private init; }
    public string NoticeDetail { get; }
    public bool HasNoticeDetail => NoticeDetail.Length > 0;

    [ObservableProperty]
    public partial bool IsNoticeExpanded { get; set; }

    public bool HasToolCalls => ToolCalls.Count > 0;

    public string ToolCallSummary
    {
        get
        {
            if (RunningTools)
            {
                var checking = ToolCalls[^1].ToolName is "run_readonly_probe" or "run_health_check" or "read_terminal_tail" or "read_remote_file";
                return AppLangResources.Get(checking ? AppLangResourceKind.SendChecking : AppLangResourceKind.ToolCallsRunning);
            }

            if (HasToolCalls && ToolCalls.All(call => call.Checked))
            {
                return ToolCalls.Count == 1 ? AppLangResources.Get(AppLangResourceKind.ChatCheckedOne) : AppLangResources.Format(AppLangResourceKind.ChatChecked, ToolCalls.Count);
            }
            return AppLangResources.Format(AppLangResourceKind.ToolCallSummary, ToolCalls.Count);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolCallSummary))]
    public partial bool RunningTools { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WaitingForReply))]
    public partial bool IsStreaming { get; set; }

    public bool WaitingForReply => IsStreaming && Volatile.Read(ref _awaitingText) == 1;
    public string WaitingText => AppLangResources.Get(HasToolCalls ? AppLangResourceKind.SendReviewing : AppLangResourceKind.SendThinking);

    [ObservableProperty]
    public partial bool IsToolCallsExpanded { get; set; }

    [ObservableProperty]
    public partial bool CanCopyResponse { get; set; }

    public bool CanReuseQuestion => Question is not null;

    // 仅本轮原始提问可回填。历史恢复、日志分析和审批续接均不附带原提问。
    internal AgentChatMessage? Question { get; private init; }
    internal DateTimeOffset CreatedUtc { get; private init; } = DateTimeOffset.UtcNow;
    internal Guid MessageId { get; private init; } = Guid.NewGuid();
    internal bool Transferable { get; set; }
    internal AiModelRef? SourceModel { get; set; }
    internal string? SourceHost { get; set; }

    internal AgentDestination Destination { get; set; }

    public static AgentChatMessage CreateStatic(AgentMessageRole role, string text) => new(role, text);

    public static AgentChatMessage CreateNotice(string summary, string detail = "") => new(AgentMessageRole.Notice, summary, noticeDetail: detail);

    public static AgentChatMessage CreateStreamingAssistant(bool record = true, AgentChatMessage? question = null)
    {
        var stream = TKCode.Arc.Markdown.DefaultServices.CreateStream();
        return new(AgentMessageRole.Assistant, string.Empty, stream) { _recording = record ? new StringBuilder() : null, Question = question };
    }

    public string GetResponseMarkdown() => _stream is { } stream ? stream.Document.GetText(0, stream.Document.Length) : Text;

    /// <summary>
    /// 线程安全地向底层 MarkdownStream 推入流式分片（无需拼接完整字符串，无需重复解析历史块）。
    /// </summary>
    public void AppendDelta(string delta)
    {
        if (delta.IsNotEmpty())
        {
            // 模型在后台推流。每次请求只在首个有效文本到达时通知一次 UI。
            if (Volatile.Read(ref _awaitingText) == 1 && delta.HasValue() && Interlocked.Exchange(ref _awaitingText, 0) == 1)
            {
                Dispatcher.UIThread.InvokeOrPost(() => OnPropertyChanged(nameof(WaitingForReply)));
            }
            _recording?.Append(delta);
            _stream!.Push(delta);
        }
    }

    public AgentToolCallItem RecordToolCall(string toolName, string detail = "", string? status = null, string? host = null)
    {
        var item = new AgentToolCallItem(toolName, detail, status) { Host = host };
        Dispatcher.UIThread.InvokeOrPost(() => AddToolCall(item));
        return item;
    }

    public void Complete()
    {
        // 网络流已经结束，立即放出平滑播放积压的尾段。流式阶段仍由 StreamMark 按显示帧合并。
        var stream = _stream!;
        CaptureText();
        _recording = null;
        stream.Complete();
        stream.Flush();
        Dispatcher.UIThread.InvokeOrPost(CompleteOnUiThread);
    }

    internal static AgentChatMessage CreatePending(PendingSend pending) => new(AgentMessageRole.Notice, string.Empty) { Pending = pending };

    internal static AgentChatMessage Restore(HistoryEntry entry)
    {
        return new AgentChatMessage(entry.Role, entry.Text)
        {
            CreatedUtc = entry.CreatedUtc,
            MessageId = entry.Id,
            SourceModel = entry.ServiceId is { } service && entry.ModelId is { } model ? new AiModelRef(service, model) : null,
            SourceHost = entry.HostId,
            Transferable = entry.Role != AgentMessageRole.Notice,
            CanCopyResponse = entry.Role == AgentMessageRole.Assistant,
        };
    }

    internal static AgentChatMessage CreateQuestion(string text, AgentImage[] images, AgentDestination destination)
    {
        return new AgentChatMessage(AgentMessageRole.User, text) { Images = images, Destination = destination };
    }

    // 模型回复和界面共用同一份文本。中断后界面追加的错误提示不属于模型回复。
    internal string CaptureText()
    {
        if (_recording is { } recording && recording.Length != Text.Length)
        {
            Text = recording.ToString();
        }
        return Text;
    }

    internal void WaitForToolSummary()
    {
        if (HasToolCalls)
        {
            RunningTools = false;
            Volatile.Write(ref _awaitingText, 1);
            OnPropertyChanged(nameof(WaitingForReply));
        }
    }

    internal void RefreshToolCallSummary()
    {
        OnPropertyChanged(nameof(ToolCallSummary));
        OnPropertyChanged(nameof(WaitingText));
    }

    private void AddToolCall(AgentToolCallItem item)
    {
        ToolCalls.Add(item);
        Volatile.Write(ref _awaitingText, 0);
        OnPropertyChanged(nameof(WaitingForReply));
        RunningTools = IsStreaming;
        if (ToolCalls.Count == 1)
        {
            OnPropertyChanged(nameof(HasToolCalls));
        }
        RefreshToolCallSummary();
    }

    private void StoreResponse()
    {
        _stream!.Completed -= StoreResponse;
        if (Text.IsEmpty())
        {
            Text = _stream.Document.GetText(0, _stream.Document.Length);
        }
        _stream = null;
        CanCopyResponse = Text.Length > 0;
    }

    private void CompleteOnUiThread()
    {
        RunningTools = false;
        IsStreaming = false;
    }
}
