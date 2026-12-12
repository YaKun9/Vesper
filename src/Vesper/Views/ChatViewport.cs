using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Vesper.Models;
using Vesper.Services;

namespace Vesper.Views;

/// <summary>聊天滚动位置属于视图，弱键确保删除对话后不保留对应的会话及文档。</summary>
internal sealed class ChatViewport
{
    private const double BottomThreshold = 24;

    private readonly ScrollViewer _viewer;
    private readonly Control _jump;
    private readonly ConditionalWeakTable<AgentConversation, Position> _positions = [];
    private AgentConversation? _session;
    private Position _position = new();
    private bool _restoring;

    internal ChatViewport(ScrollViewer viewer, Control jump)
    {
        _viewer = viewer;
        _jump = jump;
        viewer.ScrollChanged += OnScrollChanged;
    }

    internal void Bind(AgentConversation? session)
    {
        _session?.ChatMessages.CollectionChanged -= OnMessagesChanged;
        _session = session;
        session?.ChatMessages.CollectionChanged += OnMessagesChanged;
        _position = session is null ? new Position() : _positions.GetOrCreateValue(session);
        if (_position.Offset is not { } offset)
        {
            FollowToEnd();
            return;
        }

        // ItemsSource 更换时会先报告空视口。等新列表完成布局，再恢复原对话的阅读位置。
        _restoring = true;
        var position = _position;
        Dispatcher.UIThread.Post(() =>
        {
            if (position == _position && _restoring)
            {
                _restoring = false;
                _viewer.Offset = new Vector(0, offset);
                _jump.IsVisible = true;
            }
        }, DispatcherPriority.Loaded);
    }

    internal void FollowToEnd()
    {
        _restoring = false;
        _position.Offset = null;
        _viewer.ScrollToEnd();
        _jump.IsVisible = false;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset || (e.NewStartingIndex == _session?.ChatMessages.Count - 1 && e.NewItems?.OfType<AgentChatMessage>().Any(message => message.IsUser) == true))
        {
            FollowToEnd();
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_restoring || !_viewer.IsVisible || !ReferenceEquals(e.Source, _viewer))
        {
            return;
        }
        var offset = _viewer.Offset.Y;
        var maximum = _viewer.ScrollBarMaximum.Y;
        var oldExtent = _viewer.Extent.Height - e.ExtentDelta.Y;
        var oldViewport = _viewer.Viewport.Height - e.ViewportDelta.Y;
        var oldMaximum = Math.Max(0, oldExtent - oldViewport);
        // 流式输出和虚拟化测量都可能推远底部。只有用户上滚、或范围不变时的移动才会退出跟随。
        if (maximum == oldMaximum || (maximum > oldMaximum && e.OffsetDelta.Y < 0))
        {
            _position.Offset = oldMaximum - offset <= BottomThreshold ? null : offset;
        }
        else if (maximum - offset <= BottomThreshold)
        {
            _position.Offset = null;
        }

        if (_position.Offset is null && maximum != oldMaximum && offset < maximum)
        {
            _viewer.ScrollToEnd();
        }
        _jump.IsVisible = _position.Offset is not null;
    }

    private sealed class Position
    {
        internal double? Offset { get; set; }
    }
}
