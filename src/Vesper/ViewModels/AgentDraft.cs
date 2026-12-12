using Vesper.Models;

namespace Vesper.ViewModels;

/// <summary>草稿属于对话，终端关闭后仍然可用。</summary>
internal sealed class AgentDraft : IDisposable
{
    internal string Text { get; set; } = string.Empty;
    internal int SelectionStart { get; set; }
    internal int SelectionEnd { get; set; }
    internal AgentImageDraft Images { get; } = new();
    internal string? Handoff { get; set; }
    internal AgentDestination Recipient { get; set; }
    internal AgentDestination Destination { get; set; }
    internal bool IsEmpty => Text.IsEmpty() && !HasAttachments && Handoff is null;
    internal bool HasAttachments => Images.HasItems || Images.RequestsPending || Images.Error.IsNotEmpty();

    public void Dispose() => Images.Dispose();
}
