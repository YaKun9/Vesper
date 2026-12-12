using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Vesper.Views;

/// <summary>Dock 创建标签时会立刻展开文档模板，仅在挂载时构造终端界面。</summary>
public sealed class TerminalDocument : Decorator
{
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Child ??= new TerminalSessionView();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // 停靠和拆分可能在同次布局内重新挂载原视图，需要保留焦点和输入状态。
        Dispatcher.UIThread.Post(() =>
        {
            if (!this.IsAttachedToVisualTree())
            {
                Child = null;
            }
        }, DispatcherPriority.Loaded);
    }
}
