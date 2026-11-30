using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TGK.Core.Models;
using TGK.Core.Services;
using TGK.Protocol;
using TGK.Protocol.Dtos;
using Xunit;

namespace TGK.Core.Tests;

/// <summary>Two devices editing the same entries, servers restored from backups, and protocol versions (protocol 2).</summary>
public sealed class SyncConflictTests : IDisposable
{
    private const string User = "alice", Password = "correct horse";
    private readonly TempDirectory _dir = new();
    private readonly FakeTgkServer _server = new();
    private readonly List<RemoteVaultService> _services = [];
    private readonly string _secret = Totp.GenerateSecret();
    private readonly byte[] _vaultKey;

    public SyncConflictTests() => _vaultKey = _server.AddUser(User, Password, _secret);

    public void Dispose()
    {
        foreach (RemoteVaultService service in _services)
            service.Dispose();
        _dir.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private VaultItems Codec => new(_vaultKey);

    private byte[] Seal(object entity) => Codec.Encrypt(Codec.IdOf(entity), entity);

    private T Stored<T>(Guid id) =>
        VaultCrypto.DecryptItem(_vaultKey, VaultItems.IdOf(id), _server.GetItem(User, VaultItems.IdOf(id))!.Data!).Data.Deserialize<T>(TgkJson.Options)!;

    private RemoteVaultService NewService() => NewService(new MemoryCredentialStore(), _dir.Path);

    private RemoteVaultService NewService(MemoryCredentialStore store, string directory)
    {
        var service = new RemoteVaultService(new RemoteVaultOptions
        {
            BaseDirectory = directory,
            Credentials = store,
            HttpHandler = _server,
            PushDelay = TimeSpan.FromMilliseconds(10),
            PullInterval = TimeSpan.FromHours(1),
            MinRetryDelay = TimeSpan.FromMilliseconds(50),
            MaxRetryDelay = TimeSpan.FromMilliseconds(200),
            NewKdf = FakeTgkServer.TestKdf,
        });
        _services.Add(service);
        return service;
    }

    private async Task<RemoteVaultService> LoggedInAsync()
    {
        RemoteVaultService vault = NewService();
        LoginResult result = await vault.LoginAsync(FakeTgkServer.Url, User, Password, FakeTgkServer.CurrentCode(_secret), false, Ct);
        Assert.True(result.Success, result.Error);
        return vault;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20, Ct);
        Assert.True(condition(), "Condition not met within 5 s.");
    }

    /// <summary>Another device saves <paramref name="edit"/> of the server's current copy of a host.</summary>
    private void EditElsewhere(Guid hostId, Action<HostEntry> edit)
    {
        HostEntry host = Stored<HostEntry>(hostId);
        host.Id = hostId;
        edit(host);
        _server.PutItem(User, VaultItems.IdOf(hostId), Seal(host));
    }

    [Fact]
    public async Task Edits_to_different_fields_on_two_devices_are_merged_on_push()
    {
        var host = new HostEntry { Name = "web", Host = "10.0.0.1", Port = 22, Notes = "old" };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        RemoteVaultService vault = await LoggedInAsync();
        var notices = new List<string>();
        vault.Notice += notices.Add;

        // Offline here, the user changes the port; meanwhile another device changes the notes and the agent access.
        _server.Offline = true;
        HostEntry mine = vault.Current.Hosts[0].Clone();
        mine.Port = 2222;
        await vault.SaveHostAsync(mine);
        EditElsewhere(host.Id, h =>
        {
            h.Notes = "from the desktop";
            h.Options.AgentAccess = AgentAccess.Ask;
        });
        _server.Offline = false;

        await WaitUntilAsync(() => vault.PendingChanges == 0 && vault.Status == SyncState.Idle);
        HostEntry stored = Stored<HostEntry>(host.Id);
        Assert.Equal((2222, "from the desktop", AgentAccess.Ask), (stored.Port, stored.Notes, stored.Options.AgentAccess));
        HostEntry shown = vault.Current.Hosts.Single();
        Assert.Equal((2222, "from the desktop"), (shown.Port, shown.Notes));
        Assert.Empty(notices); // nothing clashed
        Assert.Contains(_server.PushRequests, p => p.Changes.Any(c => c.BaseRevision is not null));
    }

    [Fact]
    public async Task A_pulled_change_is_merged_into_an_unsent_edit()
    {
        var host = new HostEntry { Name = "db", Host = "10.0.0.2" };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        RemoteVaultService vault = await LoggedInAsync();

        // The push fails (offline), the other device's change arrives first with the next pull.
        _server.Intercept = r => r.Method.Method == "POST" && r.RequestUri!.AbsolutePath == "/api/vault"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;
        HostEntry mine = vault.Current.Hosts[0].Clone();
        mine.Name = "db-primary";
        await vault.SaveHostAsync(mine);
        EditElsewhere(host.Id, h => h.Host = "10.0.0.20");
        _server.Intercept = null;
        await vault.SyncAsync(Ct);

        await WaitUntilAsync(() => vault.PendingChanges == 0);
        Assert.Equal(("db-primary", "10.0.0.20"), (Stored<HostEntry>(host.Id).Name, Stored<HostEntry>(host.Id).Host));
        Assert.Equal(("db-primary", "10.0.0.20"), (vault.Current.Hosts[0].Name, vault.Current.Hosts[0].Host));
    }

    [Fact]
    public async Task The_same_field_changed_on_both_devices_keeps_this_devices_value_and_says_so()
    {
        var host = new HostEntry { Name = "mail", Host = "10.0.0.3", Port = 22 };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        RemoteVaultService vault = await LoggedInAsync();
        var notices = new List<string>();
        vault.Notice += notices.Add;

        _server.Offline = true;
        HostEntry mine = vault.Current.Hosts[0].Clone();
        mine.Port = 2200;
        await vault.SaveHostAsync(mine);
        EditElsewhere(host.Id, h =>
        {
            h.Port = 2300;
            h.Notes = "kept too";
        });
        _server.Offline = false;

        await WaitUntilAsync(() => vault.PendingChanges == 0 && notices.Count > 0);
        Assert.Equal((2200, "kept too"), (Stored<HostEntry>(host.Id).Port, Stored<HostEntry>(host.Id).Notes));
        string notice = Assert.Single(notices);
        Assert.Contains("“mail”", notice);
        Assert.Contains("port", notice);
    }

    [Fact]
    public async Task An_edit_elsewhere_wins_over_a_delete_here()
    {
        var host = new HostEntry { Name = "build", Host = "10.0.0.4" };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        RemoteVaultService vault = await LoggedInAsync();
        var notices = new List<string>();
        vault.Notice += notices.Add;

        _server.Offline = true;
        await vault.DeleteHostAsync(host.Id);
        Assert.Empty(vault.Current.Hosts);
        EditElsewhere(host.Id, h => h.Host = "10.0.0.40");
        _server.Offline = false;

        await WaitUntilAsync(() => vault.PendingChanges == 0 && vault.Current.Hosts.Count == 1);
        Assert.False(_server.GetItem(User, Codec.IdOf(host))!.Deleted);
        Assert.Equal("10.0.0.40", vault.Current.Hosts[0].Host);
        Assert.Contains("not deleted", Assert.Single(notices));
    }

    [Fact]
    public async Task An_edit_here_wins_over_a_delete_elsewhere()
    {
        var host = new HostEntry { Name = "ci", Host = "10.0.0.5" };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        RemoteVaultService vault = await LoggedInAsync();

        _server.Offline = true;
        HostEntry mine = vault.Current.Hosts[0].Clone();
        mine.Notes = "still needed";
        await vault.SaveHostAsync(mine);
        _server.PutItem(User, Codec.IdOf(host), null);
        _server.Offline = false;

        await WaitUntilAsync(() => vault.PendingChanges == 0 && _server.GetItem(User, Codec.IdOf(host)) is { Deleted: false });
        Assert.Equal("still needed", Stored<HostEntry>(host.Id).Notes);
        Assert.Equal("still needed", Assert.Single(vault.Current.Hosts).Notes);
    }

    [Fact]
    public async Task A_delete_here_of_something_unchanged_elsewhere_goes_through()
    {
        var host = new HostEntry { Name = "old", Host = "10.0.0.6" };
        var other = new HostEntry { Name = "other", Host = "10.0.0.7" };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        RemoteVaultService vault = await LoggedInAsync();
        _server.PutItem(User, Codec.IdOf(other), Seal(other)); // a change to another item: the delete's base still holds

        await vault.DeleteHostAsync(host.Id);
        Assert.True(_server.GetItem(User, Codec.IdOf(host))!.Deleted);
    }

    [Fact]
    public async Task A_server_restored_after_other_devices_moved_on_is_noticed_and_refilled()
    {
        // The old check (revision going backwards) cannot see this: after the restore other devices pushed so much
        // that the server's revision is already past this device's again.
        var kept = new HostEntry { Name = "kept", Host = "a" };
        var lost = new HostEntry { Name = "lost", Host = "b" };
        _server.PutItem(User, Codec.IdOf(kept), Seal(kept));
        _server.PutItem(User, Codec.IdOf(lost), Seal(lost));
        RemoteVaultService vault = await LoggedInAsync();
        long seen = _server.GetUser(User).Revision;

        string lostId = Codec.IdOf(lost);
        _server.Change(User, user =>
        {
            user.Items.Remove(lostId);
            user.Revision = 1;
        });
        for (int i = 0; i < 5; i++)
        {
            var added = new HostEntry { Name = $"new{i}", Host = "c" };
            _server.PutItem(User, Codec.IdOf(added), Seal(added));
        }
        Assert.True(_server.GetUser(User).Revision > seen);

        await vault.SyncAsync(Ct); // a pull; the first one of the session also compares the manifest

        await WaitUntilAsync(() => _server.GetItem(User, lostId) is { Deleted: false } && vault.PendingChanges == 0);
        Assert.Contains("lost", vault.Current.Hosts.Select(h => h.Name));
        Assert.Contains("new4", vault.Current.Hosts.Select(h => h.Name));
    }

    [Fact]
    public async Task After_a_restore_an_edit_another_device_made_since_is_not_overwritten()
    {
        var host = new HostEntry { Name = "h", Host = "10.0.0.9", Notes = "v1" };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        var backup = _server.GetItem(User, Codec.IdOf(host))!;
        RemoteVaultService vault = await LoggedInAsync();
        var notices = new List<string>();
        vault.Notice += notices.Add;
        // More history this device saw: the host edited again, and other entries.
        EditElsewhere(host.Id, h => h.Notes = "v2");
        for (int i = 0; i < 9; i++)
        {
            var other = new HostEntry { Name = $"o{i}", Host = "x" };
            _server.PutItem(User, Codec.IdOf(other), Seal(other));
        }
        await vault.SyncAsync(Ct);
        Assert.Equal("v2", vault.Current.Hosts.Single(h => h.Name == "h").Notes);

        // The admin rolls the server back to when the host said "v1"; another device then edits it.
        string id = Codec.IdOf(host);
        _server.Change(User, user =>
        {
            user.Items.Clear();
            user.Items[id] = backup;
            user.Revision = backup.Revision;
        });
        EditElsewhere(host.Id, h => h.Notes = "edited after the restore");

        await vault.SyncAsync(Ct);
        await WaitUntilAsync(() => vault.PendingChanges == 0 && notices.Count > 0);
        Assert.Equal("edited after the restore", Stored<HostEntry>(host.Id).Notes);
        Assert.Equal("edited after the restore", vault.Current.Hosts.Single(h => h.Name == "h").Notes);
        // The entries the backup lacked entirely come back from this device.
        Assert.Equal(10, _server.GetUser(User).Items.Values.Count(i => !i.Deleted));
        Assert.Contains("restored from an older backup", Assert.Single(notices));
    }

    [Fact]
    public async Task An_outdated_server_is_refused_before_the_password_is_used()
    {
        _server.Protocol = 1;
        RemoteVaultService vault = NewService();
        LoginResult result = await vault.LoginAsync(FakeTgkServer.Url, User, Password, FakeTgkServer.CurrentCode(_secret), false, Ct);

        Assert.False(result.Success);
        Assert.Equal(VaultError.IncompatibleServer, result.ErrorCode);
        Assert.Contains("older tgk-server", result.Error);
        Assert.DoesNotContain("POST /api/prelogin", _server.Requests);
    }

    [Fact]
    public async Task A_server_needing_a_newer_client_says_so()
    {
        _server.Intercept = r => r.RequestUri!.AbsolutePath == "/api/info"
            ? FakeTgkServer.Json(HttpStatusCode.OK, new InfoResponse(ProtocolConstants.ServerName, "9.0.0", 9, false, 9))
            : null;
        LoginResult result = await NewService().LoginAsync(FakeTgkServer.Url, User, Password, FakeTgkServer.CurrentCode(_secret), false, Ct);
        Assert.Equal(VaultError.ClientOutdated, result.ErrorCode);

        // A server that refuses a request with 426 is reported the same way.
        _server.Intercept = r => r.RequestUri!.AbsolutePath == "/api/info" ? null
            : FakeTgkServer.Json(HttpStatusCode.UpgradeRequired, new ErrorResponse(ErrorCodes.ClientOutdated, "Update TGK."));
        result = await NewService().LoginAsync(FakeTgkServer.Url, User, Password, FakeTgkServer.CurrentCode(_secret), false, Ct);
        Assert.Equal(VaultError.ClientOutdated, result.ErrorCode);
    }

    [Fact]
    public async Task Unsent_edits_keep_their_base_across_a_restart()
    {
        var host = new HostEntry { Name = "edge", Host = "10.0.0.8", Port = 22 };
        _server.PutItem(User, Codec.IdOf(host), Seal(host));
        var store = new MemoryCredentialStore();
        RemoteVaultService first = NewService(store, _dir.Path);
        Assert.True((await first.LoginAsync(FakeTgkServer.Url, User, Password, FakeTgkServer.CurrentCode(_secret), true, Ct)).Success);

        _server.Offline = true;
        HostEntry mine = first.Current.Hosts[0].Clone();
        mine.Port = 2022;
        await first.SaveHostAsync(mine);
        first.Dispose();
        EditElsewhere(host.Id, h => h.Notes = "while you were away");
        _server.Offline = false;

        RemoteVaultService second = NewService(store, _dir.Path);
        Assert.True(await second.TryRestoreSessionAsync(Ct));
        await WaitUntilAsync(() => second.PendingChanges == 0 && second.Status == SyncState.Idle);
        Assert.Equal((2022, "while you were away"), (Stored<HostEntry>(host.Id).Port, Stored<HostEntry>(host.Id).Notes));
    }
}
