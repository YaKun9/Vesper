using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Vesper.Models;
using Vesper.Services;
using Vesper.Views;

namespace Vesper.Tests;

public sealed class TerminalDeliveryTests
{
    [AvaloniaFact]
    public async Task SmallTerminalKeepsTheLastCellAndCursorInsideTheVisibleGrid()
    {
        await using var session = new SshSessionService(new HostProfile());
        foreach (var (columns, rows) in new[] { (87, 30), (38, 3), (25, 2), (1, 1), (87, 30) })
        {
            session.Resize(columns, rows, 16, 34);
            var corner = $"\x1b[{rows};{columns}H";
            session.WriteLocalAnsi($"\x1b[2J{corner}X{corner}");
            var frame = Assert.IsType<FrameSnapshot>(session.CaptureFrame(true));
            Assert.Equal(columns, frame.Columns);
            Assert.Equal(rows, frame.Rows.Length);
            Assert.Equal("X", frame.Rows[^1].TextAt(columns - 1));
            Assert.Equal((columns - 1, rows - 1), (frame.Cursor.Column, frame.Cursor.Row));
        }
    }

    [AvaloniaFact]
    public async Task OldFramesCannotReplaceTheNewBindingAndUpdatesCoalesce()
    {
        await using var first = new SshSessionService(new HostProfile());
        await using var second = new SshSessionService(new HostProfile());
        second.WriteLocalAnsi("\x1b[2J\x1b[HSECOND");
        var view = new TerminalSessionView { DataContext = first };
        var window = new Window { Width = 920, Height = 600, Content = view };
        try
        {
            window.Show();
            Frame();
            var terminal = Assert.Single(view.GetVisualDescendants().OfType<TerminalView>());
            var assigned = 0;
            terminal.PropertyChanged += (_, args) =>
            {
                if (args.Property == TerminalView.SnapshotProperty)
                {
                    assigned++;
                }
            };
            for (var i = 0; i < 128; i++)
            {
                first.WriteLocalAnsi("output\r\n");
            }
            first.WriteLocalAnsi("\x1b[2J\x1b[H\x1b[38;2;12;34;56;48;2;65;43;21mEND\x1b[0m\x1b[4;6H");
            Frame();
            Assert.Equal(1, assigned);
            var frame = Assert.IsType<FrameSnapshot>(terminal.Snapshot);
            var row = frame.Rows[0];
            Assert.Equal("E", row.TextAt(0));
            Assert.Equal((5, 3, true), (frame.Cursor.Column, frame.Cursor.Row, frame.Cursor.Visible));
            var style = row.Styles[TCell.StyleIndex(row.Cells[0])];
            Assert.Equal(TerminalColor.Rgb(12, 34, 56), style.Foreground);
            Assert.Equal(TerminalColor.Rgb(65, 43, 21), style.Background);
            first.WriteLocalAnsi("\x1b[2J\x1b[HSTALE");
            view.DataContext = second;
            Frame();
            Assert.Equal("E", terminal.Snapshot!.Rows[0].TextAt(1));
            view.IsVisible = false;
            second.WriteLocalAnsi("\x1b[2J\x1b[HUPDATED");
            view.IsVisible = true;
            Frame();
            Assert.Equal("U", terminal.Snapshot!.Rows[0].TextAt(0));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ScrollMutatesImmediatelyButOnlyCapturesOnTheCurrentBinding()
    {
        await using var first = new SshSessionService(new HostProfile());
        await using var other = new SshSessionService(new HostProfile());
        var view = new TerminalSessionView { DataContext = first };
        var window = new Window { Width = 920, Height = 600, Content = view };
        try
        {
            window.Show();
            first.WriteLocalAnsi(string.Concat(Enumerable.Repeat("content\r\n", 600)));
            Frame();
            var terminal = Assert.Single(view.GetVisualDescendants().OfType<TerminalView>());
            var start = terminal.Snapshot!.Scrollbar.Offset;
            var captured = 0;
            first.FrameUpdated += _ => captured++;

            // 第一步撞到底部，不能先把两次位移相加再滚。输出追加时须已停在历史位置。
            first.ScrollViewport(1000);
            first.ScrollViewport(-3);
            Assert.Equal(start - 3, first.CaptureFrame(true)!.Scrollbar.Offset);
            Assert.Equal(0, captured);
            first.WriteLocalAnsi("new\r\n");
            Frame();
            Assert.Equal(start - 3, terminal.Snapshot!.Scrollbar.Offset);

            captured = 0;
            for (var i = 0; i < 100; i++)
            {
                first.ScrollViewport(-1);
            }
            Assert.Equal(0, captured);
            Frame();
            Assert.Equal(1, captured);
            Assert.Equal(start - 103, terminal.Snapshot!.Scrollbar.Offset);

            first.ScrollViewport(3);
            view.DataContext = other;
            other.WriteLocalAnsi("\x1b[2J\x1b[HSECOND");
            Frame();
            Assert.Equal("E", terminal.Snapshot!.Rows[0].TextAt(1));
            Assert.Equal(1, captured);
            view.DataContext = first;
            Frame();
            Assert.Equal(start - 100, terminal.Snapshot!.Scrollbar.Offset);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PasteTargetsStayBoundToTheOriginalBroadcastAndConnection()
    {
        await using var a = await LoopbackHost.StartAsync();
        await using var b = await LoopbackHost.StartAsync();
        using var manager = new SessionManager { IsBroadcastEnabled = true };
        var source = manager.CreateSession(a.Profile);
        var target = manager.CreateSession(b.Profile);
        await a.ConnectAsync(source);
        await b.ConnectAsync(target);
        var stale = manager.CapturePasteBroadcast(source)!;
        manager.IsBroadcastEnabled = false;
        manager.IsBroadcastEnabled = true;
        stale("stale"u8.ToArray());
        var oldTarget = manager.CapturePasteBroadcast(source)!;
        target.Disconnect();
        await b.ConnectAsync(target);
        oldTarget("old"u8.ToArray());
        manager.RouteText(source, "汉字\x03\r");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!a.Input.EndsWith('\r') || !b.Input.EndsWith('\r'))
        {
            await Task.Delay(5, timeout.Token);
        }
        Assert.Equal("汉字\x03\r", a.Input);
        Assert.Equal(a.Input, b.Input);
    }

    [Fact]
    public async Task QueueRejectsTheWholePasteWhenFullAndRetainsOrder()
    {
        var queue = new TerminalInputQueue();
        const int PayloadBytes = 1024 * 1024;
        for (var i = 0; i < 8; i++)
        {
            var payload = new byte[PayloadBytes];
            Array.Fill(payload, (byte)i);
            Assert.True(queue.TryWrite(payload));
        }
        Assert.False(queue.TryWrite("extra"u8.ToArray()));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var consumed = 0;
        var drain = queue.RunAsync(data =>
        {
            Assert.InRange(data.Length, 1, 64 * 1024);
            Assert.False(data.Span.ContainsAnyExcept((byte)(consumed / PayloadBytes)));
            consumed += data.Length;
            if (consumed == 8 * PayloadBytes)
            {
                cancel.Cancel();
            }
        }, _ => throw new InvalidOperationException(), cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain);
        Assert.Equal(8 * PayloadBytes, consumed);
    }

    [AvaloniaFact]
    public async Task TailStartingInsidePrivateKeyDoesNotReturnTheBody()
    {
        await using var session = new SshSessionService(new HostProfile());
        session.WriteLocalAnsi("-----BEGIN OPENSSH PRIVATE KEY-----\r\n");
        session.WriteLocalAnsi(string.Concat(Enumerable.Repeat("synthetic-body\r\n", 15)));
        Assert.Equal("[REDACTED_PRIVATE_KEY]", session.ReadTerminalTail(10));
        session.WriteLocalAnsi("-----END OPENSSH PRIVATE KEY-----\r\nvisible\r\n");
        Assert.Equal("[REDACTED_PRIVATE_KEY]\nvisible", session.ReadTerminalTail(10));
    }

    [AvaloniaFact]
    public async Task TerminalTailUsesLogicalLinesAndRedactsAfterTakingTheSuffix()
    {
        await using var session = new SshSessionService(new HostProfile());
        session.Resize(20, 10, 8, 16);
        session.WriteLocalAnsi("\x1b[2J\x1b[H" + string.Concat(Enumerable.Repeat("old\r\n", 30)));
        session.WriteLocalAnsi("1\r\n2\r\n3\r\n4\r\n5\r\n\r\n6\r\n\x1b[32m中文\x1b[0m\r\n1234567890123456789012345\r\ntoken=example\r\n\r\n");
        Assert.Equal("1\n2\n3\n4\n5\n\n6\n中文\n1234567890123456789012345\ntoken=[REDACTED_SECRET]", session.ReadTerminalTail(10));
    }

    private static void Frame()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
    }
}
