using Vesper.Services;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class ConnectionDeliveryTests
{
    [AvaloniaFact]
    public async Task TerminalAcceptsInputBeforeFileServiceIsReady()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        host.HoldFiles();
        var connecting = host.ConnectAsync(session);
        try
        {
            await UntilAsync(() => host.WaitingForFiles && session.IsConnected);
            Assert.False(connecting.IsCompleted);
            Assert.Null(session.OpenFiles());
            Assert.True(session.PreparingFiles);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadRemoteFileAsync("/sample", TestContext.Current.CancellationToken));
            Assert.IsType<SshTransport.FilesPreparingException>(error.InnerException);
            session.SendText("before-files");
            await UntilAsync(() => host.Input == "before-files");
        }
        finally
        {
            host.ReleaseFiles();
        }
        await connecting;
        Assert.False(session.PreparingFiles);
        var files = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        Assert.Same(files, session.OpenFiles());
    }

    [AvaloniaFact]
    public async Task StoppingDuringFileSetupAllowsImmediateFreshLogin()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        host.HoldFiles();
        var connecting = host.ConnectAsync(session);
        try
        {
            await UntilAsync(() => host.WaitingForFiles && session.IsConnected);
            var id = session.InputConnectionId;
            session.Disconnect();
            Assert.False(session.CanDisconnect);
            var next = host.ConnectAsync(session);
            await UntilAsync(() => session.IsConnected);
            Assert.NotEqual(id, session.InputConnectionId);
            host.ReleaseFiles();
            await Task.WhenAll(next, connecting);
            Assert.True(session.IsConnected);
            Assert.True(Assert.IsType<SftpWorkspace>(session.OpenFiles()).IsCurrent);
        }
        finally
        {
            host.ReleaseFiles();
        }
    }

    [AvaloniaFact]
    public async Task ClosingWhileVersionIsHeldDrainsEvenBeforeTheServerResponds()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        host.HoldFiles();
        var connecting = host.ConnectAsync(session);
        try
        {
            await UntilAsync(() => host.WaitingForFiles && session.IsConnected);
            var close = session.DisposeAsync().AsTask();
            await Task.WhenAll(connecting, close).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Null(session.InputConnectionId);
            Assert.Null(session.OpenFiles());
        }
        finally
        {
            host.ReleaseFiles();
        }
    }

    [AvaloniaTheory]
    [InlineData("agent")]
    [InlineData("text")]
    [InlineData("download")]
    public async Task ReconnectingCancelsThePreviousFileReadBeforeItsResponseArrives(string operation)
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        var path = Path.Join(host.Root.FullName, "sample");
        var folder = host.Root.Parent!.FullName;
        var gate = Path.Join(folder, "hold-read");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await File.WriteAllTextAsync(path, "old", limit.Token);
        await File.WriteAllTextAsync(gate, string.Empty, limit.Token);
        var workspace = Assert.IsType<SftpWorkspace>(session.OpenFiles());
        using var target = new MemoryStream();
        var previous = operation switch
        {
            "agent" => session.ReadRemoteFileAsync("/sample", limit.Token),
            "text" => workspace.OpenTextAsync("/sample", limit.Token),
            "download" => workspace.DownloadAsync("/sample", target, limit.Token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        try
        {
            await UntilAsync(() => File.Exists(Path.Join(folder, "reading")));
            Assert.False(previous.IsCompleted);
            session.Disconnect();
            await host.ConnectAsync(session);
            Task WaitForReadAsync() => previous.WaitAsync(TimeSpan.FromSeconds(4));
            if (operation == "agent")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(WaitForReadAsync);
            }
            else
            {
                var failure = await Assert.ThrowsAsync<RemoteFileException>(WaitForReadAsync);
                Assert.Equal(RemoteFileFailure.Disconnected, failure.Failure);
            }
            Assert.Equal(0, target.Length);
            Assert.False(limit.IsCancellationRequested);
        }
        finally
        {
            File.Delete(gate);
        }
        await File.WriteAllTextAsync(path, "new", limit.Token);
        Assert.Equal("new", await session.ReadRemoteFileAsync("/sample", limit.Token));
    }

    [AvaloniaFact]
    public async Task PendingTrustBlocksOnlyTheSameQuickConnectTarget()
    {
        await using var first = await LoopbackHost.StartAsync();
        await using var second = await LoopbackHost.StartAsync();
        await using var third = await LoopbackHost.StartAsync();
        await using var fourth = await LoopbackHost.StartAsync("ssh-ed25519");
        using var manager = new SessionManager();
        var vm = new MainViewModel(manager, new OpsAgentService(manager));
        await second.ConnectAsync(manager.CreateSession(second.Profile));
        manager.ActiveSession!.Disconnect();
        await third.ConnectAsync(manager.CreateSession(third.Profile));
        manager.ActiveSession!.Disconnect();
        fourth.UseIdentity(false);
        await fourth.ConnectAsync(manager.CreateSession(fourth.Profile));
        manager.ActiveSession!.Disconnect();
        fourth.Profile.PrivateKeyPath = string.Empty;
        fourth.Profile.Password = "rejected";
        var command = vm.QuickConnectHostCommand;
        var pending = command.ExecuteAsync(first.Profile);
        await UntilAsync(() => manager.ActiveSession?.HostKeyConfirmation.Request is not null);
        var waiting = manager.ActiveSession!;
        Assert.False(command.CanExecute(first.Profile.Clone()));
        Assert.True(command.CanExecute(second.Profile));
        second.HoldFiles();
        var quick = command.ExecuteAsync(second.Profile);
        var preparing = manager.ActiveSession!;
        try
        {
            await UntilAsync(() => second.WaitingForFiles && preparing.IsConnected);
            Assert.False(command.CanExecute(second.Profile));
            preparing.SendText("ready");
            var normal = command.ExecuteAsync(third.Profile);
            var connected = manager.ActiveSession!;
            var rejected = command.ExecuteAsync(fourth.Profile);
            var failed = manager.ActiveSession!;
            await Task.WhenAll(normal, rejected).WaitAsync(TimeSpan.FromSeconds(5));
            await UntilAsync(() => second.Input == "ready");
            Assert.False(failed.IsConnected);
            Assert.True(failed.HasSameTarget(fourth.Profile));
            Assert.True(connected.IsConnected);
            Assert.NotNull(connected.OpenFiles());
            Assert.False(quick.IsCompleted);
            Assert.Null(preparing.OpenFiles());
            Assert.NotNull(waiting.HostKeyConfirmation.Request);
        }
        finally
        {
            second.ReleaseFiles();
        }
        await quick;
        Assert.True(command.CanExecute(second.Profile));
        Assert.True(preparing.IsConnected);
        Assert.NotNull(preparing.OpenFiles());
        Assert.NotNull(waiting.HostKeyConfirmation.Request);
        waiting.Disconnect();
        await pending;
        Assert.True(command.CanExecute(first.Profile));
        Assert.Null(KnownHostsStore.Current.Lookup(first.Profile.Host, first.Profile.Port).PublicKeyBase64);
    }

    [AvaloniaFact]
    public async Task BatchKeepsSlotsAvailableWhileOtherTargetsAwaitTrust()
    {
        await using var pending = await LoopbackHost.StartAsync();
        await using var ready = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        await ready.ConnectAsync(manager.CreateSession(ready.Profile));
        manager.ActiveSession!.Disconnect();
        var targets = Enumerable.Range(0, 9).Select(i =>
        {
            var profile = pending.Profile.Clone();
            profile.Id = $"host{i}";
            return profile;
        }).ToList();
        targets.Add(ready.Profile);
        var list = new HostListViewModel(manager, targets, _ => false) { IsBatchMode = true };
        list.ToggleVisibleCommand.Execute(null);
        var batch = list.ConnectSelectedCommand.ExecuteAsync(null);
        await UntilAsync(() => manager.Sessions.Count(s => s.HostKeyConfirmation.Request is not null) == 9 && manager.Sessions.Any(s => s.IsConnected));
        Assert.True(manager.ActiveSession!.HasSameTarget(ready.Profile));
        Assert.False(manager.IsBroadcastEnabled);
        foreach (var session in manager.Sessions.Where(s => s.HostKeyConfirmation.Request is not null))
        {
            session.Disconnect();
        }
        await batch;
        Assert.Single(manager.Sessions, s => s.IsConnected);
        Assert.Null(KnownHostsStore.Current.Lookup(pending.Profile.Host, pending.Profile.Port).PublicKeyBase64);
    }

    [AvaloniaFact]
    public async Task DirectDisconnectWithoutClosingTheShellInvalidatesIdleSession()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await host.DropConnectionsAsync(directDisconnect: true);
        await UntilAsync(() => !session.IsConnected);
        Assert.Null(session.InputConnectionId);
        Assert.Null(session.OpenFiles());
    }

    [AvaloniaFact]
    public async Task ApprovalRequestedWhileTrustIsPendingCannotEnterTheNewConnection()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var session = manager.CreateSession(host.Profile);
        var connecting = session.ConnectAsync();
        await UntilAsync(() => session.HostKeyConfirmation.Request is not null);
        var agent = new OpsAgentService(manager);
        var conversation = manager.Conversations.For(session);
        var answer = Vesper.Models.AgentChatMessage.CreateStreamingAssistant();
        await agent.AskAsync(conversation, host.Ai, "request", answer, TestContext.Current.CancellationToken);
        answer.Complete();
        Assert.NotNull(conversation.PendingApproval);
        session.HostKeyConfirmation.Request!.TrustCommand.Execute(null);
        await connecting;
        Assert.True(session.IsConnected);
        Assert.Null(conversation.PendingApproval);
        Assert.Null(conversation.AgentSession);
        Assert.Empty(host.Commands);
    }

    [AvaloniaFact]
    public async Task QueuedBatchLoginSeesRevocationBeforeItTakesTheNetworkSlot()
    {
        await using var host = await LoopbackHost.StartAsync();
        await using var session = new SshSessionService(host.Profile);
        await host.ConnectAsync(session);
        session.Disconnect();
        var store = KnownHostsStore.Current;
        var entry = store.Lookup(host.Profile.Host, host.Profile.Port);
        using var slot = new SemaphoreSlim(0, 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var login = session.ConnectAsync(slot, timeout.Token);
        await UntilAsync(() => session.IsConnecting);
        store.Revoke(entry);
        slot.Release();
        await UntilAsync(() => session.HostKeyConfirmation.Request is not null || login.IsCompleted);
        Assert.False(session.IsConnected);
        var request = Assert.IsType<HostKeyRequest>(session.HostKeyConfirmation.Request);
        Assert.False(request.IsReplacement);
        Assert.Equal(1, slot.CurrentCount);
        request.CancelCommand.Execute(null);
        await login;
        Assert.Null(store.Lookup(entry.Host, entry.Port).PublicKeyBase64);
    }

    [AvaloniaTheory]
    [InlineData("ssh-ed25519")]
    [InlineData("ssh-rsa")]
    [InlineData("ecdsa-sha2-nistp256")]
    public async Task Pkcs8AuthenticationPreservesTheGeneratedPublicKey(string algorithm)
    {
        await using var host = await LoopbackHost.StartAsync(algorithm);
        foreach (var encrypted in new[] { false, true })
        {
            host.UseIdentity(encrypted);
            await using var session = new SshSessionService(host.Profile);
            await host.ConnectAsync(session);
            Assert.True(session.IsConnected);
            Assert.NotNull(session.OpenFiles());
        }

        host.Profile.PrivateKeyPassphrase = "incorrect";
        await using var rejected = new SshSessionService(host.Profile);
        var error = await Record.ExceptionAsync(() => rejected.ConnectAsync(TestContext.Current.CancellationToken));
        Assert.NotNull(error);
        Assert.False(rejected.IsConnected);
        Assert.Null(rejected.OpenFiles());
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
