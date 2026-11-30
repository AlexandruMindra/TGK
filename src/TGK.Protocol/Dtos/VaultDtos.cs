using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TGK.Protocol.Dtos;

/// <summary>A stored item. <see cref="Data"/> is the sealed payload, or null for a tombstone.</summary>
public sealed record VaultItem(string Id, long Revision, bool Deleted, byte[]? Data, DateTimeOffset UpdatedAt);

/// <summary>
/// <c>GET /api/vault?since=rev</c>: items (tombstones included) with a revision greater than <c>since</c>, oldest first.
/// A large result comes in pages: with <see cref="HasMore"/> set, <see cref="Revision"/> is the last item's and the
/// client asks again with <c>since</c> = that revision.
/// </summary>
public sealed record VaultPullResponse(long Revision, IReadOnlyList<VaultItem> Items, bool HasMore = false);

/// <summary>
/// An upsert, or a delete when <see cref="Data"/> is null. <see cref="BaseRevision"/> is the revision of the item the
/// change was made on (0: the item did not exist); the server applies the change only if the item still has that
/// revision, and otherwise reports a conflict. Null applies it whatever the item's revision (last write wins).
/// </summary>
public sealed record VaultChange(
    string Id,
    byte[]? Data,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? BaseRevision = null);

/// <summary><c>POST /api/vault</c>, applied in one transaction.</summary>
public sealed record VaultPushRequest(IReadOnlyList<VaultChange> Changes);

public sealed record AppliedChange(string Id, long Revision);

/// <summary>
/// <see cref="Conflicts"/>: the changes not applied because their item changed after their base revision, as the item
/// is now on the server (a tombstone if it was deleted, revision 0 and no data if it never existed).
/// </summary>
public sealed record VaultPushResponse(
    long Revision,
    IReadOnlyList<AppliedChange> Applied,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<VaultItem>? Conflicts = null);

/// <summary>One item of <see cref="VaultManifestResponse"/>.</summary>
public sealed record ManifestEntry(string Id, long Revision, bool Deleted);

/// <summary>
/// <c>GET /api/vault/manifest</c>: every item's id and revision (tombstones included), without data. A client compares
/// it with what it synced to notice a server restored from an older backup.
/// </summary>
public sealed record VaultManifestResponse(long Revision, IReadOnlyList<ManifestEntry> Items);
