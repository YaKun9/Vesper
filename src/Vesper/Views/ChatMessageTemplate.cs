using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Vesper.Models;

namespace Vesper.Views;

/// <summary>回收消息行时只创建当前角色的视觉树，避免普通提问也挂载整套 Markdown 和工具控件。</summary>
public sealed class ChatMessageTemplate : IDataTemplate
{
    public IDataTemplate User { get; set; } = null!;
    public IDataTemplate ImageQuestion { get; set; } = null!;
    public IDataTemplate Connection { get; set; } = null!;
    public IDataTemplate Notice { get; set; } = null!;
    public IDataTemplate Assistant { get; set; } = null!;

    public bool Match(object? data) => data is AgentChatMessage;

    public Control? Build(object? param)
    {
        var message = (AgentChatMessage)param!;
        return message.Role switch
        {
            AgentMessageRole.User => (message.Images.Count > 0 ? ImageQuestion : User).Build(param),
            AgentMessageRole.Notice => (message.Pending is null ? Notice : Connection).Build(param),
            AgentMessageRole.Assistant => Assistant.Build(param),
            _ => throw new ArgumentOutOfRangeException(nameof(param)),
        };
    }
}
