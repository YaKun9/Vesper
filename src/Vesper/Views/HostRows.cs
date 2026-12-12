using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Vesper.Views;

// 主机列表只有一种行模板。直接复用整行，避免 ContentPresenter 离开可视树时丢弃已有子树。
public sealed class HostRows : ItemsControl
{
    protected override Type StyleKeyOverride => typeof(ItemsControl);

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) => ItemTemplate!.Build(item)!;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Up or Key.Down or Key.Home or Key.End) || e.Source is not Button source)
        {
            base.OnKeyDown(e);
            return;
        }

        // 行容器本身不可聚焦。默认导航会逐行滚动寻找可聚焦容器，实际目标是按钮或批选框。
        var row = source.GetVisualAncestors().OfType<Control>().First(c => c.GetVisualParent() == ItemsPanelRoot);
        var current = IndexFromContainer(row);
        var target = e.Key switch
        {
            Key.Home => 0,
            Key.End => ItemCount - 1,
            Key.Up => current - 1,
            _ => current + 1,
        };
        e.Handled = true;
        if (target != current && target >= 0 && target < ItemCount)
        {
            ScrollIntoView(target);
            var next = ContainerFromIndex(target)!;
            var action = next.GetVisualDescendants().OfType<Button>().First(button => button.Focusable && button.IsEffectivelyVisible);
            action.Focus(NavigationMethod.Directional, e.KeyModifiers);
        }
    }
}
