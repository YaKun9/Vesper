using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;

namespace Vesper.Tests;

public sealed class HostGroupTests
{
    [AvaloniaFact]
    public void UngroupedLegacyHostsCanMoveWithoutLosingCredentialsOrTags()
    {
        var store = new MemorySettingsStore
        {
            Json = """
                {"Hosts":[{"Name":"database","Tag":"Production"},{"Name":"other","Group":"Staging"}]}
                """,
        };
        var settings = AppSettings.Load(store);
        var db = settings.Hosts[0];
        db.Password = "private-password";
        db.PrivateKeyPassphrase = "private-passphrase";
        using var sessions = new SessionManager();
        var list = new HostListViewModel(sessions, settings.Hosts, updated =>
        {
            settings.Hosts = updated;
            settings.Save();
            return true;
        })
        {
            IsBatchMode = true,
        };
        list.SelectedGroup = list.Groups.Single(group => group.Name == string.Empty);
        var row = Assert.Single(list.Rows);
        Assert.Same(db, row.Profile);
        row.IsSelected = true;
        list.Destination = "  Data  ";
        list.MoveSelectedCommand.Execute(null);
        Assert.Empty(list.Rows);
        Assert.False(list.HasSelection);
        Assert.DoesNotContain("private-", store.Json, StringComparison.Ordinal);
        var saved = AppSettings.Load(store);
        Assert.Equal("Staging", saved.Hosts[1].Group);
        Assert.Equal("Data", saved.Hosts[0].Group);
        Assert.Equal(db.Id, saved.Hosts[0].Id);
        Assert.Equal("Production", saved.Hosts[0].Tag);
        Assert.Equal(db.Password, saved.Hosts[0].Password);
        Assert.Equal(db.PrivateKeyPassphrase, saved.Hosts[0].PrivateKeyPassphrase);
        list.SelectedGroup = list.Groups.Single(group => group.Name == "Data");
        list.ToggleVisibleCommand.Execute(null);
        list.UngroupSelectedCommand.Execute(null);
        Assert.Empty(AppSettings.Load(store).Hosts[0].Group);
    }

    [AvaloniaFact]
    public void FiltersClearStaleSelectionsAndFailedSavesAreAtomic()
    {
        HostProfile[] hosts =
        [
            new() { Name = "database", Group = "Europe", Host = "db1", Tag = "Live" },
            new() { Name = "web", Group = "europe", Host = "web1", Tag = "Dev" },
            new() { Name = "other", Group = "Asia", Host = "web2", Tag = "Live" },
        ];
        using var sessions = new SessionManager();
        List<HostProfile>? proposed = null;
        var list = new HostListViewModel(sessions, hosts, updated =>
        {
            proposed = updated;
            return false;
        })
        {
            IsBatchMode = true,
        };
        list.ToggleVisibleCommand.Execute(null);
        Assert.Equal(3, list.SelectionCount);
        list.SelectedGroup = list.Groups.Single(group => group.Name == "Europe");
        Assert.False(list.HasSelection);
        Assert.Equal(2, list.Rows.Count);
        list.ToggleVisibleCommand.Execute(null);
        list.Search = "live";
        Assert.False(list.HasSelection);
        var first = Assert.Single(list.Rows);
        Assert.Same(hosts[0], first.Profile);
        first.IsSelected = true;
        list.Destination = "Staging";
        list.MoveSelectedCommand.Execute(null);
        Assert.NotNull(proposed);
        Assert.Equal("Staging", proposed[0].Group);
        Assert.Same(hosts[1], proposed[1]);
        Assert.Same(hosts[2], proposed[2]);
        Assert.Equal("Europe", first.Profile.Group);
        Assert.True(list.HasSelection);
        list.IsBatchMode = false;
        Assert.False(list.HasSelection);
        list.Search = "WEB1";
        Assert.Same(hosts[1], Assert.Single(list.Rows).Profile);
        list.Search = "EUROPE";
        Assert.Equal(2, list.Rows.Count);
    }

    [AvaloniaFact]
    public async Task BatchIgnoresUnselectedAliasesAndContinuesPastOneFailure()
    {
        await using var host = await LoopbackHost.StartAsync();
        using var sessions = new SessionManager();
        var alias = host.Profile.Clone();
        alias.Id = "other";
        var untouched = sessions.CreateSession(alias);
        await host.ConnectAsync(untouched);

        var invalid = new HostProfile { Name = "requires confirmation", LegacyCredential = "local-only" };
        var list = new HostListViewModel(sessions, [invalid, host.Profile, alias], _ => false) { IsBatchMode = true };
        list.Rows[0].IsSelected = true;
        list.Rows[1].IsSelected = true;
        await list.ConnectSelectedCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var connected = Assert.Single(sessions.Sessions, s => s.HasSameTarget(host.Profile));
        Assert.True(connected.IsConnected);
        Assert.False(Assert.Single(sessions.Sessions, s => s.HasSameTarget(invalid)).IsConnected);
        Assert.True(untouched.IsConnected);
        Assert.False(sessions.IsBroadcastEnabled);
        list.Rows[0].IsSelected = false;
        await list.ConnectSelectedCommand.ExecuteAsync(null);
        Assert.Single(sessions.Sessions, s => s.HasSameTarget(host.Profile));

        var second = sessions.CreateSession(host.Profile);
        await host.ConnectAsync(second);
        list.DisconnectSelectedCommand.Execute(null);
        Assert.True(untouched.IsConnected);
        Assert.False(connected.IsConnected);
        Assert.False(second.IsConnected);
        Assert.False(sessions.IsBroadcastEnabled);
    }

    [AvaloniaFact]
    public async Task BatchRequiresIndependentHostKeyDecisions()
    {
        await using var accepted = await LoopbackHost.StartAsync();
        await using var declined = await LoopbackHost.StartAsync();
        using var manager = new SessionManager();
        var list = new HostListViewModel(manager, [accepted.Profile, declined.Profile], _ => false) { IsBatchMode = true };
        list.ToggleVisibleCommand.Execute(null);
        var before = KnownHostsStore.Current.Lookup(declined.Profile.Host, declined.Profile.Port);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var pending = list.ConnectSelectedCommand.ExecuteAsync(null);
        while (manager.Sessions.Count < 2 || manager.Sessions.Any(s => s.HostKeyConfirmation.Request is null))
        {
            await Task.Delay(15, timeout.Token);
        }
        var first = Assert.Single(manager.Sessions, s => s.HasSameTarget(accepted.Profile));
        var second = Assert.Single(manager.Sessions, s => s.HasSameTarget(declined.Profile));
        Assert.False(first.IsConnected);
        Assert.False(second.IsConnected);
        var trust = Assert.IsType<HostKeyRequest>(first.HostKeyConfirmation.Request);
        var cancel = Assert.IsType<HostKeyRequest>(second.HostKeyConfirmation.Request);
        Assert.NotEqual(trust.Fingerprint, cancel.Fingerprint);
        trust.TrustCommand.Execute(null);
        cancel.CancelCommand.Execute(null);
        await pending.WaitAsync(timeout.Token);

        Assert.True(first.IsConnected);
        Assert.False(second.IsConnected);
        Assert.True(before.SameTrust(KnownHostsStore.Current.Lookup(declined.Profile.Host, declined.Profile.Port)));
        Assert.False(manager.IsBroadcastEnabled);
    }
}
