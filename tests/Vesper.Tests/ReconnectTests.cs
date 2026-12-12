using System.Net.Sockets;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;

namespace Vesper.Tests;

public sealed class ReconnectTests
{
    [AvaloniaFact]
    public void AutoReconnectIsOptInAndSavedPerHost()
    {
        var store = new MemorySettingsStore { Json = """{"Hosts":[{"Name":"existing"}]}""" };
        var settings = AppSettings.Load(store);
        var profile = Assert.Single(settings.Hosts);
        Assert.False(profile.AutoReconnect);
        profile.AutoReconnect = true;
        settings.Hosts.Add(new HostProfile());
        settings.Save();

        var loaded = AppSettings.Load(store);
        Assert.True(loaded.Hosts[0].Clone().AutoReconnect);
        Assert.False(loaded.Hosts[1].AutoReconnect);
    }

    [AvaloniaFact]
    public void RapidDropsShareTheLimitAndStableConnectionsResetIt()
    {
        var clock = new ReconnectClock();
        var plan = new SshReconnectPlan(new HostProfile(), clock);
        foreach (var seconds in new[] { 2, 4, 8 })
        {
            plan.Connected();
            clock.Advance(1);
            Assert.True(plan.TryAdvance());
            Assert.Equal(seconds, SshReconnectPlan.DelaySeconds(plan.Attempt));
        }
        Assert.False(plan.TryAdvance());
        Assert.False(plan.TryAdvance());
        plan.Connected();
        clock.Advance(30);
        Assert.True(plan.TryAdvance());
        Assert.Equal(1, plan.Attempt);
    }

    [Fact]
    public void RetryOnlyExplicitNetworkFailures()
    {
        Assert.True(SshTransport.IsNetworkFailure(new SocketException((int)SocketError.ConnectionReset)));
        Assert.False(SshTransport.IsNetworkFailure(new HostKeyDeclinedException()));
        Assert.False(SshTransport.IsNetworkFailure(new HostKeyChangedException()));
        Assert.False(SshTransport.IsNetworkFailure(new TrustConflictException()));
        Assert.False(SshTransport.IsNetworkFailure(new SshTransport.MissingCredentialsException()));
        Assert.False(SshTransport.IsNetworkFailure(new IOException()));
        Assert.False(SshTransport.IsNetworkFailure(new OperationCanceledException()));
    }

    [AvaloniaFact]
    public async Task OnlyOptedInSessionsRecoverAndNothingIsReplayed()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var disabled = manager.CreateSession(host.Profile);
        await host.ConnectAsync(disabled);
        host.Profile.AutoReconnect = true;
        var enabled = manager.CreateSession(host.Profile);
        await host.ConnectAsync(enabled);
        var agent = new OpsAgentService(manager);
        var conversation = manager.Conversations.For(enabled);
        var message = AgentChatMessage.CreateStreamingAssistant();
        await agent.AskAsync(conversation, host.Ai, "request", message, TestContext.Current.CancellationToken);
        message.Complete();
        Assert.NotNull(conversation.PendingApproval);

        await host.DropConnectionsAsync();
        await UntilAsync(() => enabled.WaitingAttempt == 1 && !disabled.IsConnected);
        Assert.True(enabled.CanDisconnect);
        Assert.False(disabled.CanDisconnect);
        Assert.Null(conversation.PendingApproval);
        Assert.Null(conversation.AgentSession);
        enabled.SendText("offline");
        await UntilAsync(() => enabled.IsConnected);
        Assert.False(disabled.IsConnected);
        Assert.Equal(0, enabled.WaitingAttempt);
        Assert.Null(conversation.PendingApproval);
        enabled.SendText("marker");
        await UntilAsync(() => host.Input.EndsWith("marker", StringComparison.Ordinal));
        Assert.Equal("marker", host.Input);
        Assert.Empty(host.Commands);
    }

    [AvaloniaFact]
    public async Task StopAndDisableDuringBackoffPreventLateReconnect()
    {
        await using var host = await LoopbackHost.StartAsync();
        host.Profile.AutoReconnect = true;
        await using var stopped = new SshSessionService(host.Profile);
        await using var disabled = new SshSessionService(host.Profile);
        await using var manual = new SshSessionService(host.Profile);
        await host.ConnectAsync(stopped);
        await host.ConnectAsync(disabled);
        await host.ConnectAsync(manual);
        await host.DropConnectionsAsync();
        await UntilAsync(() => stopped.WaitingAttempt == 1 && disabled.WaitingAttempt == 1 && manual.WaitingAttempt == 1);
        stopped.Disconnect();
        disabled.DisableAutoReconnect();
        await host.ConnectAsync(manual);
        var files = manual.OpenFiles();
        Assert.NotNull(files);
        Assert.False(stopped.CanDisconnect);
        Assert.False(disabled.CanDisconnect);
        Assert.True(manual.IsConnected);
        await Task.Delay(TimeSpan.FromMilliseconds(2400), TestContext.Current.CancellationToken);
        Assert.False(stopped.CanDisconnect);
        Assert.False(disabled.CanDisconnect);
        Assert.Same(files, manual.OpenFiles());
        manual.Disconnect();
        Assert.False(manual.CanDisconnect);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!ready())
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class ReconnectClock : TimeProvider
    {
        private long _ticks;

        public override long GetTimestamp() => _ticks;

        internal void Advance(int seconds) => _ticks += seconds * TimestampFrequency;
    }
}
