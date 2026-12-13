using Vesper.Models;

namespace Vesper.Services;

/// <summary>仅决定本次 SSH 连接上 AI 工具的权限。</summary>
public enum AgentAccessMode
{
    ReadOnly,
    Standard,
    Full,
}

/// <summary>只在用户主动开启完全访问时创建。对话框返回后复核原连接、活动标签和模型服务。</summary>
internal sealed class FullAccessRequest(AgentConversation session, ConversationTarget binding, long activation, long connectionId, AiSettings settings)
{
    private readonly AiModelRef _model = settings.Reference;
    private readonly long _revision = settings.Revision;
    internal AgentConversation Conversation { get; } = session;
    internal ConversationTarget Binding { get; } = binding;
    internal SshSessionService Session { get; } = binding.Terminal;
    internal AgentAuthorization Expected { get; } = session.Authorization;
    internal string HostName { get; } = binding.DisplayName;
    internal string EndpointSummary { get; } = binding.Terminal.EndpointSummary;
    internal string Model { get; } = settings.Model;
    internal string ServiceEndpoint { get; } = settings.Endpoint;
    internal AiProtocol Protocol { get; } = settings.Protocol;

    internal bool IsCurrent(AgentConversation active, long revision)
    {
        return activation == revision && ReferenceEquals(Conversation, active) && !Binding.Released && Binding.CanGrant && active.Targets.Selected.Contains(Binding) && HostName == Binding.DisplayName && EndpointSummary == Session.EndpointSummary && active.Settings is { } service && Matches(Session.AgentConnectionId, service);
    }

    internal bool Matches(long? id, AiSettings service)
    {
        return id == connectionId && service.Reference == _model && service.Revision == _revision && Protocol == service.Protocol && Model == service.Model;
    }
}

/// <summary>每次授权变化都换一个对象。即使用户重新选择相同模式，旧回合也无法复用新授权。</summary>
internal sealed class AgentAuthorization(AgentAccessMode mode, FullAccessRequest? grant = null)
{
    internal AgentAccessMode Mode { get; } = mode;

    internal bool Allows(long? id, AiSettings settings) => Mode != AgentAccessMode.Full || grant!.Matches(id, settings);

    internal AgentAuthorization Revoke() => new(Mode == AgentAccessMode.Full ? AgentAccessMode.Standard : Mode);
}
