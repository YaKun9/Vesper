using Microsoft.Extensions.AI;
using Vesper.Localization;
using static Vesper.Localization.AppLangResourceKind;

namespace Vesper.Services;

/// <summary>
/// 仅由当前对话的执行者读写。传输线程只替换整份历史，不遍历界面或等待回复。
/// 保存本次运行已交付的文字和执行状态，不持有消息对象、附件、协议会话或工具参数。
/// </summary>
internal sealed class AgentReconnectHistory
{
    private readonly List<Turn> _turns = [];

    internal bool HasTurns => _turns.Count != 0;

    internal void Record(string? question, AgentTurnContext context)
    {
        var reply = context.AssistantMessage;
        var text = reply.CaptureText();
        // 超窗、服务拒绝或停止时可能从未收到回复。无内容的失败请求不能在重连时再次发送。
        if (text.IsBlank() && !reply.HasToolCalls && context.Receipts.Count == 0)
        {
            return;
        }
        if (question is not null)
        {
            _turns.Add(new Turn(question.HasValue() ? question : AppLangResources.Get(PastAttachment)));
        }
        // 审批续接没有新问题，归入发起审批的原回合。
        var turn = _turns[^1];
        if (text.HasValue())
        {
            turn.Replies.Add(text);
        }
        turn.Replies.AddRange(context.Receipts);
    }

    // 只给新的 SDK 会话补一次。保留角色和回合边界，仍由 AiRequestPolicy 按模型窗口裁剪。
    internal List<ChatMessage> Restore(ChatMessage question)
    {
        var messages = new List<ChatMessage>(_turns.Count * 2 + 1);
        foreach (var turn in _turns)
        {
            messages.Add(new ChatMessage(ChatRole.User, turn.Question));
            var answer = turn.Replies.Count == 0 ? AppLangResources.Get(InterruptedConversation) : string.Join("\n", turn.Replies);
            messages.Add(new ChatMessage(ChatRole.Assistant, answer));
        }
        messages.Add(question);
        return messages;
    }

    private sealed class Turn(string question)
    {
        internal string Question { get; } = question;
        internal List<string> Replies { get; } = [];
    }
}
