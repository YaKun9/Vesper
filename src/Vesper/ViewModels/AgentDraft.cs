namespace Vesper.ViewModels;

/// <summary>一份草稿只属于一个标签。未打开会话时的草稿在明确发送时才移交给新标签。</summary>
internal sealed class AgentDraft : IDisposable
{
    internal string Text { get; set; } = string.Empty;
    internal int SelectionStart { get; set; }
    internal int SelectionEnd { get; set; }
    internal AgentImageDraft Images { get; } = new();
    internal (long? Connection, long Service) Destination { get; set; }
    internal bool IsEmpty => Text.IsEmpty() && !HasAttachments;
    internal bool HasAttachments => Images.HasItems || Images.RequestsPending || Images.Error.IsNotEmpty();

    public void Dispose() => Images.Dispose();
}
