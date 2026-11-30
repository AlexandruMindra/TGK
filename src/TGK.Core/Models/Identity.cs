using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TGK.Core.Models;

public enum AuthKind
{
    Password,
    PrivateKey,
}

/// <summary>
/// Reusable credentials that hosts can reference. Secrets live only in memory on the client;
/// the vault service owns their storage.
/// </summary>
public sealed class Identity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string? Username { get; set; }

    /// <summary>The sign-in method; meaningless while <see cref="IsKnownAuthKind"/> is false. Setting it replaces an unknown method.</summary>
    [JsonIgnore]
    public AuthKind AuthKind
    {
        get => _authKind;
        set
        {
            _authKind = value;
            UnknownAuthKind = null;
        }
    }

    private AuthKind _authKind = AuthKind.Password;

    /// <summary>
    /// A sign-in method this version does not know (from a newer client), saved back unchanged; null otherwise. The
    /// identity's saved credentials are then never used to sign in (they may belong to that other method), and it
    /// cannot be edited here.
    /// </summary>
    [JsonIgnore]
    public JsonElement? UnknownAuthKind { get; private set; }

    [JsonIgnore]
    public bool IsKnownAuthKind => UnknownAuthKind is null;

    [JsonInclude, JsonPropertyName("authKind")]
    internal JsonElement AuthKindJson
    {
        get => UnknownAuthKind ?? SyncedEnum.Write(_authKind);
        set => (_authKind, UnknownAuthKind) = SyncedEnum.Read<AuthKind>(value, allowNumbers: true);
    }

    public string? Password { get; set; }

    /// <summary>Private key text (OpenSSH, PEM/PKCS#8 or PuTTY format).</summary>
    public string? PrivateKey { get; set; }

    public string? Passphrase { get; set; }

    /// <summary>Cached display info for the key, e.g. <c>ssh-ed25519</c> (see <c>KeyInspector</c>).</summary>
    public string? KeyType { get; set; }

    /// <summary>Cached public key fingerprint, <c>SHA256:...</c> as printed by OpenSSH.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Members this version does not know (e.g. from a newer client), kept so that saving does not drop them.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; set; }

    public Identity Clone()
    {
        var copy = (Identity)MemberwiseClone();
        copy.Unknown = Unknown is null ? null : new(Unknown);
        return copy;
    }
}
