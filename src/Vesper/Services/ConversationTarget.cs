using System.ComponentModel;

namespace Vesper.Services;

/// <summary>一份绑定只借用一扇终端的连接。换绑时即使主机及连接代际相同也会产生新的绑定身份。</summary>
internal sealed class ConversationTarget : IDisposable
{
    private readonly AgentConversation _owner;

    internal ConversationTarget(AgentConversation owner, SshSessionService terminal)
    {
        _owner = owner;
        Terminal = terminal;
        terminal.ConnectionEnding += OnEnding;
        terminal.PropertyChanged += OnTerminalChanged;
    }

    internal Guid Id { get; } = Guid.NewGuid();
    internal SshSessionService Terminal { get; }

    public void Dispose()
    {
        Terminal.ConnectionEnding -= OnEnding;
        Terminal.PropertyChanged -= OnTerminalChanged;
    }

    private Task OnEnding() => _owner.EndConnectionAgentContext(this);

    private void OnTerminalChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SshSessionService.IsConnected) or nameof(SshSessionService.HostName))
        {
            _owner.RefreshTarget();
        }
    }
}
