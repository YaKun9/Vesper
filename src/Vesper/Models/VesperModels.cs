using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using StreamMark.Avalonia;
using Vesper.Localization;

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

    public bool HasSameTarget(HostProfile other)
    {
        return Id.EqualsOrdinal(other.Id) &&
            Host.Trim().EqualsIgnoreCase(other.Host.Trim()) &&
            Port == other.Port &&
            Username.Trim().EqualsOrdinal(other.Username.Trim());
    }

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
}

public sealed class AiSettings
{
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial string Detail { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial string Status { get; set; }

    public string DisplayText => Detail.IsBlank() ? $"{ToolName} · {Status}" : $"{ToolName} ({Detail}) · {Status}";
}

public sealed partial class AgentChatMessage : ObservableObject
{
    private AgentChatMessage(AgentMessageRole role, string text, MarkdownStream? stream = null, string noticeDetail = "")
    {
        Role = role;
        Text = text;
        NoticeDetail = noticeDetail;
        Stream = stream;
        IsStreaming = stream is not null;
        stream?.Completed += () => CanCopyResponse = stream.Document.Length > 0;
    }

    public AgentMessageRole Role { get; }
    public string Text { get; }
    public string Timestamp { get; } = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public MarkdownStream? Stream { get; }

    public ObservableCollection<AgentToolCallItem> ToolCalls { get; } = [];

    public bool IsUser => Role == AgentMessageRole.User;
    public bool IsAssistant => Role == AgentMessageRole.Assistant;
    public bool IsNotice => Role == AgentMessageRole.Notice;

    public string NoticeDetail { get; }
    public bool HasNoticeDetail => NoticeDetail.Length > 0;

    [ObservableProperty]
    public partial bool IsNoticeExpanded { get; set; }

    public bool HasToolCalls => ToolCalls.Count > 0;

    public string ToolCallSummary
    {
        get
        {
            if (IsStreaming)
            {
                return AppLangResources.Get(AppLangResourceKind.ToolCallsRunning);
            }

            return AppLangResources.Format(AppLangResourceKind.ToolCallSummary, ToolCalls.Count);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolCallSummary))]
    public partial bool IsStreaming { get; set; }

    [ObservableProperty]
    public partial bool IsToolCallsExpanded { get; set; }

    [ObservableProperty]
    public partial bool CanCopyResponse { get; set; }

    public static AgentChatMessage CreateStatic(AgentMessageRole role, string text) => new(role, text);

    public static AgentChatMessage CreateNotice(string summary, string detail = "") => new(AgentMessageRole.Notice, summary, noticeDetail: detail);

    public static AgentChatMessage CreateStreamingAssistant()
    {
        var stream = TKCode.Arc.Markdown.DefaultServices.CreateStream();
        return new(AgentMessageRole.Assistant, string.Empty, stream);
    }

    public string GetResponseMarkdown() => Stream!.Document.GetText(0, Stream.Document.Length);

    /// <summary>
    /// 线程安全地向底层 MarkdownStream 推入流式分片（无需拼接完整字符串，无需重复解析历史块）。
    /// </summary>
    public void AppendDelta(string delta)
    {
        if (delta.IsNotEmpty())
        {
            Stream!.Push(delta);
        }
    }

    public AgentToolCallItem RecordToolCall(string toolName, string detail = "", string? status = null)
    {
        var item = new AgentToolCallItem(toolName, detail, status);
        Dispatcher.UIThread.InvokeOrPost(() => AddToolCall(item));
        return item;
    }

    public void Complete()
    {
        Stream!.Complete();
        Dispatcher.UIThread.InvokeOrPost(CompleteOnUiThread);
    }

    internal void RefreshToolCallSummary() => OnPropertyChanged(nameof(ToolCallSummary));

    private void AddToolCall(AgentToolCallItem item)
    {
        ToolCalls.Add(item);
        if (ToolCalls.Count == 1)
        {
            IsToolCallsExpanded = IsStreaming;
            OnPropertyChanged(nameof(HasToolCalls));
        }
        RefreshToolCallSummary();
    }

    private void CompleteOnUiThread()
    {
        IsStreaming = false;
        IsToolCallsExpanded = false;
    }
}
