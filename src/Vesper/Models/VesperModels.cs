using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using StreamMark.Avalonia;
using Vesper.Localization;

namespace Vesper.Models;

public sealed class HostProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = AppLangResources.Get(AppLangResourceKind.DefaultHostName);
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "root";

    [JsonIgnore]
    public string Password { get; set; } = string.Empty;

    public string PrivateKeyPath { get; set; } = string.Empty;
    public string Tag { get; set; } = "Dev";

    public string EndpointSummary => $"{Username}@{Host}:{Port}";

    public bool HasSameTarget(HostProfile other) =>
        string.Equals(Id, other.Id, StringComparison.Ordinal) &&
        string.Equals(Host.Trim(), other.Host.Trim(), StringComparison.OrdinalIgnoreCase) &&
        Port == other.Port &&
        string.Equals(Username.Trim(), other.Username.Trim(), StringComparison.Ordinal);

    public HostProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        Host = Host,
        Port = Port,
        Username = Username,
        Password = Password,
        PrivateKeyPath = PrivateKeyPath,
        Tag = Tag
    };
}

public sealed class AiSettings
{
    public string Endpoint { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";

    [JsonIgnore]
    public string ApiKey { get; set; } = string.Empty;
}

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error,
    Agent
}

public sealed record LogEntry(string Timestamp, string Source, string Message, LogLevel Level = LogLevel.Info)
{
    public string Header => $"[{Timestamp}] [{Source}]";
}

public enum AgentMessageRole
{
    System,
    User,
    Assistant,
    Notice
}

public sealed partial class AgentToolCallItem : ObservableObject
{
    public string ToolName { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    private string _detail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    private string _status;

    public AgentToolCallItem(string toolName, string detail = "", string? status = null)
    {
        ToolName = toolName;
        _detail = detail;
        _status = status ?? AppLangResources.Get(AppLangResourceKind.ToolRunning);
    }

    public string DisplayText => string.IsNullOrWhiteSpace(Detail)
        ? $"⚡ {ToolName} · {Status}"
        : $"⚡ {ToolName} ({Detail}) · {Status}";
}

public sealed partial class AgentChatMessage : ObservableObject
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public AgentMessageRole Role { get; }
    public string Author { get; }
    public string Timestamp { get; } = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    public MarkdownStream Stream { get; }

    public ObservableCollection<AgentToolCallItem> ToolCalls { get; } = [];

    public bool IsUser => Role == AgentMessageRole.User;
    public bool IsAssistant => Role == AgentMessageRole.Assistant;
    public bool IsNotice => Role is AgentMessageRole.Notice or AgentMessageRole.System;

    [ObservableProperty]
    private bool _hasToolCalls;

    [ObservableProperty]
    private bool _isStreaming;

    private AgentChatMessage(AgentMessageRole role, string author, bool isStreaming)
    {
        Role = role;
        Author = author;
        _isStreaming = isStreaming;
        Stream = TKCode.Arc.Markdown.DefaultServices.CreateStream();
        Stream.ShowCaret = isStreaming;
    }

    public static AgentChatMessage CreateStatic(AgentMessageRole role, string author, string markdown)
    {
        var msg = new AgentChatMessage(role, author, isStreaming: false);
        if (!string.IsNullOrEmpty(markdown))
        {
            msg.Stream.Push(markdown);
        }
        msg.Stream.Complete();
        return msg;
    }

    public static AgentChatMessage CreateStreamingAssistant(string? author = null)
    {
        return new AgentChatMessage(
            AgentMessageRole.Assistant,
            author ?? AppLangResources.Get(AppLangResourceKind.AgentAuthor),
            isStreaming: true);
    }

    /// <summary>
    /// 线程安全地向底层 MarkdownStream 推入流式分片（无需拼接完整字符串，无需重复解析历史块）。
    /// </summary>
    public void AppendDelta(string delta)
    {
        if (!string.IsNullOrEmpty(delta))
        {
            Stream.Push(delta);
        }
    }

    public AgentToolCallItem RecordToolCall(string toolName, string detail = "", string? status = null)
    {
        var item = new AgentToolCallItem(toolName, detail, status);
        if (Dispatcher.UIThread.CheckAccess())
        {
            ToolCalls.Add(item);
            HasToolCalls = true;
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                ToolCalls.Add(item);
                HasToolCalls = true;
            });
        }
        return item;
    }

    public void Complete()
    {
        Stream.Complete();
        if (Dispatcher.UIThread.CheckAccess())
        {
            IsStreaming = false;
        }
        else
        {
            Dispatcher.UIThread.Post(() => IsStreaming = false);
        }
    }
}
