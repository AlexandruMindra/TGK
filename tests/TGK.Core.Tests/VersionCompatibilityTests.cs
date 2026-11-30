using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using TGK.Core.Models;
using TGK.Core.Services;
using TGK.Core.Ssh;
using TGK.Protocol;
using Xunit;

namespace TGK.Core.Tests;

/// <summary>
/// An older client must not lose what a newer one wrote: unknown members, unknown enum values and items it cannot read
/// at all survive its edits (the server stores items opaquely, so only the client can keep them).
/// </summary>
public sealed class VersionCompatibilityTests
{
    private static readonly Guid GroupId = Guid.NewGuid(), HostId = Guid.NewGuid(), IdentityId = Guid.NewGuid();

    private readonly byte[] _key = VaultCrypto.NewVaultKey();
    private readonly VaultItems _items;

    public VersionCompatibilityTests() => _items = new VaultItems(_key);

    private byte[] Seal(string id, string kind, string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return VaultCrypto.EncryptItem(_key, id, kind, document.RootElement.Clone(), TgkJson.Options);
    }

    private JsonElement Open(string id, byte[] data) => VaultCrypto.DecryptItem(_key, id, data).Data;

    // What a newer client might write: members and enum values this version does not know, at every level.
    private Dictionary<string, (string Kind, string Json)> NewerClientItems() => new()
    {
        [VaultItems.IdOf(GroupId)] = (ItemKinds.Group, """
            { "name": "Prod", "futureGroup": 1, "options": { "agentAccess": "supervised", "futureOption": [1, 2] } }
            """),
        [VaultItems.IdOf(IdentityId)] = (ItemKinds.Identity, """
            { "name": "ci", "username": "deploy", "authKind": "certificate", "password": "not-for-this-method",
              "certificate": "CERT", "futureIdentity": { "a": 1 } }
            """),
        [VaultItems.IdOf(HostId)] = (ItemKinds.Host, $$"""
            { "name": "web", "host": "web.example.com", "groupId": "{{GroupId}}", "identityId": "{{IdentityId}}", "futureHost": "x",
              "options": { "agentAccess": "supervised", "keepAliveSeconds": 5 },
              "tunnels": [
                { "kind": "localSocket", "bindAddress": "0.0.0.0", "bindPort": 9000, "socketPath": "/run/app.sock" },
                { "kind": "local", "bindPort": 8080, "destinationHost": "db", "destinationPort": 5432, "futureTunnel": true } ] }
            """),
        [_items.KnownHostId("web.example.com", 22)] = (ItemKinds.KnownHost, """
            { "host": "web.example.com", "port": 22, "keyType": "ssh-ed25519", "fingerprintSha256": "SHA256:abc",
              "addedAt": "2026-01-01T00:00:00+00:00", "futureKnownHost": true }
            """),
        [_items.SettingsId] = (ItemKinds.Settings, """
            { "defaults": { "keepAliveSeconds": 5, "agentAccess": "supervised", "futureDefault": 1 }, "futureSettings": { "theme": "x" } }
            """),
        [_items.WorkspaceId] = (ItemKinds.Workspace, $$"""
            { "restoreTabs": true, "activeTab": 0, "savedAt": "2026-01-01T00:00:00+00:00", "futureWorkspace": 4,
              "tabs": [ { "hostId": "{{HostId}}", "futureTab": 1 }, { "host": "h", "port": 22 } ],
              "splits": [ { "root": { "children": [ { "tab": 0, "futurePane": 1 }, { "tab": 1 } ], "futureNode": 2 }, "futureSplit": 3 } ] }
            """),
    };

    [Fact]
    public void NewerClientVault_EditedByThisVersion_KeepsEverythingItDoesNotKnow()
    {
        var vault = new VaultData();
        foreach ((string id, (string kind, string json)) in NewerClientItems())
            _items.ApplyOrHide(vault, id, Seal(id, kind, json));

        // Read, with the unknown values flagged.
        HostEntry host = Assert.Single(vault.Hosts);
        Assert.False(host.Tunnels[0].IsKnownKind);
        Assert.True(host.Tunnels[1].IsKnownKind);
        Assert.Equal(ForwardKind.Local, host.Tunnels[1].Kind);
        Assert.Equal(AgentAccess.Off, host.Options.AgentAccess); // the safe side
        Assert.NotNull(host.Options.UnknownAgentAccess);
        Assert.False(Assert.Single(vault.Identities).IsKnownAuthKind);
        Assert.Single(vault.Groups);
        Assert.Single(vault.KnownHosts);
        Assert.Equal(5, vault.Defaults.KeepAliveSeconds);
        Assert.True(vault.Workspace.RestoreTabs);

        // Edit unrelated things, the way the client does (clone, change, save).
        VaultData edited = vault.ShallowCopy();
        HostEntry renamedHost = host.Clone();
        renamedHost.Name = "web 2";
        renamedHost.Tunnels[1].Enabled = false;
        VaultEdits.SaveHost(renamedHost)(edited);
        Identity renamedIdentity = vault.Identities[0].Clone();
        renamedIdentity.Name = "ci 2";
        VaultEdits.SaveIdentity(renamedIdentity)(edited);
        HostGroup renamedGroup = vault.Groups[0].Clone();
        renamedGroup.Name = "Production";
        VaultEdits.SaveGroup(renamedGroup)(edited);
        edited.KnownHosts[0] = vault.KnownHosts[0].Clone();
        HostOptions defaults = vault.Defaults.Clone();
        defaults.KeepAliveSeconds = 6;
        VaultEdits.SaveDefaults(defaults)(edited);
        Workspace workspace = vault.Workspace.Clone();
        workspace.ActiveTab = 1;
        VaultEdits.SaveWorkspace(workspace)(edited);

        Dictionary<string, JsonElement> saved = _items.Diff(vault, edited)
            .ToDictionary(c => c.Id, c => Open(c.Id, _items.Encrypt(c.Id, c.Entity!)));
        Assert.Equal(6, saved.Count);

        JsonElement savedHost = saved[VaultItems.IdOf(HostId)];
        Assert.Equal("web 2", savedHost.GetProperty("name").GetString());
        Assert.Equal("x", savedHost.GetProperty("futureHost").GetString());
        Assert.Equal("supervised", savedHost.GetProperty("options").GetProperty("agentAccess").GetString());
        JsonElement unknownTunnel = savedHost.GetProperty("tunnels")[0];
        Assert.Equal("localSocket", unknownTunnel.GetProperty("kind").GetString());
        Assert.Equal("/run/app.sock", unknownTunnel.GetProperty("socketPath").GetString());
        JsonElement knownTunnel = savedHost.GetProperty("tunnels")[1];
        Assert.Equal("local", knownTunnel.GetProperty("kind").GetString());
        Assert.False(knownTunnel.GetProperty("enabled").GetBoolean());
        Assert.True(knownTunnel.GetProperty("futureTunnel").GetBoolean());

        JsonElement savedIdentity = saved[VaultItems.IdOf(IdentityId)];
        Assert.Equal("ci 2", savedIdentity.GetProperty("name").GetString());
        Assert.Equal("certificate", savedIdentity.GetProperty("authKind").GetString());
        Assert.Equal("CERT", savedIdentity.GetProperty("certificate").GetString());
        Assert.Equal(1, savedIdentity.GetProperty("futureIdentity").GetProperty("a").GetInt32());

        JsonElement savedGroup = saved[VaultItems.IdOf(GroupId)];
        Assert.Equal(1, savedGroup.GetProperty("futureGroup").GetInt32());
        Assert.Equal("supervised", savedGroup.GetProperty("options").GetProperty("agentAccess").GetString());
        Assert.Equal(2, savedGroup.GetProperty("options").GetProperty("futureOption")[1].GetInt32());

        Assert.True(saved[_items.KnownHostId("web.example.com", 22)].GetProperty("futureKnownHost").GetBoolean());

        JsonElement savedSettings = saved[_items.SettingsId];
        Assert.Equal("x", savedSettings.GetProperty("futureSettings").GetProperty("theme").GetString());
        Assert.Equal(6, savedSettings.GetProperty("defaults").GetProperty("keepAliveSeconds").GetInt32());
        Assert.Equal(1, savedSettings.GetProperty("defaults").GetProperty("futureDefault").GetInt32());
        Assert.Equal("supervised", savedSettings.GetProperty("defaults").GetProperty("agentAccess").GetString());

        JsonElement savedWorkspace = saved[_items.WorkspaceId];
        Assert.Equal(1, savedWorkspace.GetProperty("activeTab").GetInt32());
        Assert.Equal(4, savedWorkspace.GetProperty("futureWorkspace").GetInt32());
        Assert.Equal(1, savedWorkspace.GetProperty("tabs")[0].GetProperty("futureTab").GetInt32());
        JsonElement split = savedWorkspace.GetProperty("splits")[0];
        Assert.Equal(3, split.GetProperty("futureSplit").GetInt32());
        Assert.Equal(2, split.GetProperty("root").GetProperty("futureNode").GetInt32());
        Assert.Equal(1, split.GetProperty("root").GetProperty("children")[0].GetProperty("futurePane").GetInt32());

        // The edits did not change the snapshot they were made from.
        Assert.Equal("web", vault.Hosts[0].Name);
        Assert.Equal(5, vault.Defaults.KeepAliveSeconds);
    }

    [Fact]
    public void SavingFreshDefaults_KeepsTheSettingsANewerVersionStoresBesideThem()
    {
        var vault = new VaultData();
        (string kind, string json) = NewerClientItems()[_items.SettingsId];
        _items.Apply(vault, _items.SettingsId, Seal(_items.SettingsId, kind, json));

        VaultData edited = vault.ShallowCopy();
        VaultEdits.SaveDefaults(new HostOptions { KeepAliveSeconds = 7 })(edited);

        JsonElement saved = Open(_items.SettingsId, _items.Encrypt(_items.SettingsId, Assert.Single(_items.Diff(vault, edited)).Entity!));
        Assert.Equal(7, saved.GetProperty("defaults").GetProperty("keepAliveSeconds").GetInt32());
        Assert.Equal("x", saved.GetProperty("futureSettings").GetProperty("theme").GetString());
    }

    [Fact]
    public void UnknownTunnelKind_IsNeverTreatedAsAKnownOne()
    {
        PortForward tunnel = JsonSerializer.Deserialize<PortForward>("""{ "kind": "localSocket", "bindAddress": "0.0.0.0", "bindPort": 9000 }""", TgkJson.Options)!;

        Assert.False(tunnel.IsKnownKind);
        Assert.Null(tunnel.Validate()); // its rules are the newer version's: saving the host is not blocked
        Assert.False(tunnel.IsOpenToNetwork);
        Assert.StartsWith("? 0.0.0.0:9000", tunnel.ToString());
        Assert.Contains("\"kind\": \"localSocket\"", JsonSerializer.Serialize(tunnel.Clone(), TgkJson.Options));

        // Connecting keeps it in the request (the session reports it as failed instead of starting it).
        var host = new HostEntry { Host = "h", Tunnels = [tunnel] };
        SshConnectRequest request = SshConnectRequest.ForHost(new VaultData { Hosts = [host] }, host) with { Username = "u", Password = "p" };
        Assert.Null(request.Validate());

        tunnel.Kind = ForwardKind.Dynamic; // the user's own choice replaces it
        Assert.True(tunnel.IsKnownKind);
        Assert.Contains("\"kind\": \"dynamic\"", JsonSerializer.Serialize(tunnel, TgkJson.Options));

        // Numbers were accepted before; a defined one still is, an undefined one is kept as it was.
        Assert.Equal(ForwardKind.Remote, JsonSerializer.Deserialize<PortForward>("""{ "kind": 1 }""", TgkJson.Options)!.Kind);
        PortForward numbered = JsonSerializer.Deserialize<PortForward>("""{ "kind": 7 }""", TgkJson.Options)!;
        Assert.False(numbered.IsKnownKind);
        Assert.Contains("\"kind\": 7", JsonSerializer.Serialize(numbered, TgkJson.Options));
    }

    [Fact]
    public void UnknownAuthKind_NeverSignsInWithTheSavedSecrets()
    {
        Identity identity = JsonSerializer.Deserialize<Identity>("""
            { "name": "ci", "username": "deploy", "authKind": "certificate", "password": "pw", "privateKey": "KEY" }
            """, TgkJson.Options)!;
        Assert.False(identity.IsKnownAuthKind);

        SshConnectRequest request = SshConnectRequest.ForHost(new HostEntry { Host = "h" }, identity);
        Assert.Equal("deploy", request.Username);
        Assert.Null(request.Password);
        Assert.Null(request.PrivateKey);
        Assert.Null(request.Passphrase);

        Identity copy = identity.Clone();
        Assert.False(copy.IsKnownAuthKind);
        copy.AuthKind = AuthKind.PrivateKey; // a deliberate change replaces it
        Assert.True(copy.IsKnownAuthKind);
        Assert.Equal("KEY", SshConnectRequest.ForHost(new HostEntry { Host = "h" }, copy).PrivateKey);
        Assert.Contains("\"authKind\": \"certificate\"", JsonSerializer.Serialize(identity, TgkJson.Options));

        Assert.Equal(AuthKind.PrivateKey, JsonSerializer.Deserialize<Identity>("""{ "authKind": 1 }""", TgkJson.Options)!.AuthKind);
        Assert.Equal(AuthKind.PrivateKey, JsonSerializer.Deserialize<Identity>("""{ "authKind": "PrivateKey" }""", TgkJson.Options)!.AuthKind);
        Assert.Equal(AuthKind.Password, JsonSerializer.Deserialize<Identity>("""{ "name": "x" }""", TgkJson.Options)!.AuthKind);
    }

    [Fact]
    public void UnknownAgentAccess_ActsAsOff_AndIsSavedBackUnchanged()
    {
        HostOptions options = JsonSerializer.Deserialize<HostOptions>("""{ "agentAccess": "supervised" }""", TgkJson.Options)!;
        Assert.Equal(AgentAccess.Off, options.AgentAccess);
        Assert.False(options.IsEmpty);
        Assert.Null(options.Validate());
        Assert.Contains("\"agentAccess\": \"supervised\"", JsonSerializer.Serialize(options.Clone(), TgkJson.Options));

        // It overrides an inherited mode with the safe one, as it did before.
        var group = new HostGroup { Name = "g", Options = new HostOptions { AgentAccess = AgentAccess.Full } };
        var host = new HostEntry { Host = "h", GroupId = group.Id, Options = options };
        Assert.Equal(AgentAccess.Off, EffectiveOptions.Resolve(new VaultData { Groups = [group], Hosts = [host] }, host).AgentAccess.Value);

        HostOptions numbered = JsonSerializer.Deserialize<HostOptions>("""{ "agentAccess": 3 }""", TgkJson.Options)!;
        Assert.Equal(AgentAccess.Off, numbered.AgentAccess); // a number was never written: not read as Full
        Assert.Contains("\"agentAccess\": 3", JsonSerializer.Serialize(numbered, TgkJson.Options));

        options.AgentAccess = AgentAccess.ReadOnly;
        Assert.Null(options.UnknownAgentAccess);
        Assert.Contains("\"agentAccess\": \"readOnly\"", JsonSerializer.Serialize(options, TgkJson.Options));
        options.AgentAccess = null;
        Assert.True(options.IsEmpty);
    }

    [Fact]
    public void UnreadableItem_HidesTheStaleCopy_AndRefusesToSaveOverIt()
    {
        var host = new HostEntry { Name = "web", Host = "web.example.com" };
        string id = _items.IdOf(host);
        var vault = new VaultData();
        _items.ApplyOrHide(vault, id, _items.Encrypt(id, host));
        Assert.Single(vault.Hosts);

        // A newer version of the host this one cannot read (here: a field whose type changed).
        Assert.Throws<JsonException>(() => _items.ApplyOrHide(vault, id, Seal(id, ItemKinds.Host, """{ "host": "web.example.com", "port": "ssh" }""")));
        Assert.Empty(vault.Hosts);
        Assert.True(_items.IsUnreadable(id));

        VaultData edited = vault.ShallowCopy();
        VaultEdits.SaveHost(host)(edited); // e.g. an editor still open on the stale copy
        Assert.Throws<InvalidOperationException>(() => _items.Diff(vault, edited));

        // A readable version (or a delete) ends it.
        host.Name = "web 2";
        _items.ApplyOrHide(vault, id, _items.Encrypt(id, host));
        Assert.Equal("web 2", Assert.Single(vault.Hosts).Name);
        Assert.False(_items.IsUnreadable(id));
        edited = vault.ShallowCopy();
        VaultEdits.SaveHost(host)(edited);
        Assert.Single(_items.Diff(vault, edited));
    }

    [Fact]
    public void UnreadableSettings_GoBackToBuiltIn_AndAreNotSavedOver()
    {
        var vault = new VaultData();
        _items.ApplyOrHide(vault, _items.SettingsId, _items.Encrypt(_items.SettingsId, new HostOptions { KeepAliveSeconds = 5 }));
        Assert.Equal(5, vault.Defaults.KeepAliveSeconds);

        byte[] damaged = _items.Encrypt(_items.SettingsId, new HostOptions { KeepAliveSeconds = 6 });
        damaged[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => _items.ApplyOrHide(vault, _items.SettingsId, damaged));
        Assert.True(vault.Defaults.IsEmpty);

        VaultData edited = vault.ShallowCopy();
        VaultEdits.SaveDefaults(new HostOptions { KeepAliveSeconds = 7 })(edited);
        Assert.Contains("vault settings", Assert.Throws<InvalidOperationException>(() => _items.Diff(vault, edited)).Message);

        // Other items are still saved.
        edited = vault.ShallowCopy();
        VaultEdits.SaveGroup(new HostGroup { Name = "g" })(edited);
        Assert.Single(_items.Diff(vault, edited));
    }
}
