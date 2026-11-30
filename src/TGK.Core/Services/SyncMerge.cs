using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TGK.Core.Models;
using TGK.Protocol;

namespace TGK.Core.Services;

/// <summary>
/// Three-way merge of one vault item when this device's unsent edit meets a newer version from another device
/// (a pull, or a push the server refused as a conflict).
/// </summary>
/// <remarks>
/// <para>
/// Items are compared as JSON, property by property and into nested objects (a host's options): what only one side
/// changed since the base is taken from that side, so edits to different fields of the same host both survive. When
/// both sides changed the same property differently, this device's value wins (the edit the user just made here) and
/// the clash is reported. Arrays and other values count as one value each.
/// </para>
/// <para>
/// An edit wins over a delete on the other side, so nothing someone changed disappears: a host deleted here but edited
/// elsewhere stays (with the other edit), and one edited here but deleted elsewhere is kept. Saved tabs (the workspace)
/// follow the latest save as a whole. An item this client cannot read (a newer client's format) is never overwritten:
/// the other version is kept and this device's edit dropped.
/// </para>
/// </remarks>
internal static class SyncMerge
{
    /// <summary>The merged item (null: deleted) and whether it is just the remote version, with a notice for the user, if any.</summary>
    public sealed record Outcome(byte[]? Data, bool SameAsRemote, string? Notice);

    /// <param name="baseData">The server's item the local edit was made on (null: there was none).</param>
    /// <param name="local">This device's unsent version (null: deleted here).</param>
    /// <param name="remote">The server's current version (null: deleted or never there).</param>
    public static Outcome Merge(byte[] vaultKey, string id, byte[]? baseData, byte[]? local, byte[]? remote)
    {
        Item? theirs;
        try
        {
            theirs = Open(vaultKey, id, remote);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            CoreLog.Warn($"Vault item {id} changed on another device in a form this version cannot read; keeping that version, not this device's edit.");
            return new Outcome(remote, true, "An entry was changed on another device by a newer version of TGK; that version was kept. Update TGK on this device.");
        }
        Item? mine, origin;
        try
        {
            mine = Open(vaultKey, id, local);
            origin = TryOpen(vaultKey, id, baseData);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            CoreLog.Warn($"Could not merge vault item {id}: {ex.Message}; keeping this device's version.");
            return new Outcome(local, false, null);
        }

        if (mine is null && theirs is null)
            return new Outcome(null, true, null);

        if (mine is null)
        {
            // Deleted here. If the other side did not change it since, the delete stands; otherwise its edit wins.
            if (origin is not null && Same(origin, theirs!))
                return new Outcome(null, false, null);
            return new Outcome(remote, true, $"“{Label(theirs!)}” was changed on another device, so it was not deleted here.");
        }

        if (theirs is null)
        {
            // Deleted on the other side. Unchanged here: let it go; changed here: keep it.
            if (origin is not null && Same(origin, mine))
                return new Outcome(null, true, null);
            return new Outcome(local, false, origin is null ? null : $"“{Label(mine)}” was deleted on another device; it was kept because it was changed here.");
        }

        if (mine.Kind != theirs.Kind)
            return new Outcome(local, false, null);

        if (mine.Kind == ItemKinds.Workspace)
        {
            // Saved tabs go by the latest save (see VaultItems.IsNewerWorkspace).
            bool theirsNewer = SavedAt(theirs.Data) is { } t && (SavedAt(mine.Data) is not { } m || t > m);
            return theirsNewer ? new Outcome(remote, true, null) : new Outcome(local, false, null);
        }

        var clashes = new List<string>();
        JsonNode? merged = MergeValue(origin?.Kind == mine.Kind ? origin.Data : null, mine.Data, theirs.Data, "", clashes);
        if (JsonNode.DeepEquals(merged, theirs.Data))
            return new Outcome(remote, true, null);
        byte[] data = VaultCrypto.EncryptItem(vaultKey, id, mine.Kind, merged, TgkJson.Options);
        string? notice = clashes.Count == 0 ? null
            : $"“{Label(mine)}” was also changed on another device; this device's {Describe(clashes)} kept, everything else merged.";
        return new Outcome(data, false, notice);
    }

    private sealed record Item(string Kind, JsonNode? Data);

    private static Item? Open(byte[] vaultKey, string id, byte[]? data)
    {
        if (data is null)
            return null;
        VaultItemPayload payload = VaultCrypto.DecryptItem(vaultKey, id, data);
        return new Item(payload.Kind, JsonNode.Parse(payload.Data.GetRawText()));
    }

    private static Item? TryOpen(byte[] vaultKey, string id, byte[]? data)
    {
        try
        {
            return Open(vaultKey, id, data);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null; // merge as if the item was new
        }
    }

    private static bool Same(Item a, Item b) => a.Kind == b.Kind && JsonNode.DeepEquals(a.Data, b.Data);

    /// <summary>The merged value; <paramref name="path"/> names it in <paramref name="clashes"/>.</summary>
    private static JsonNode? MergeValue(JsonNode? origin, JsonNode? mine, JsonNode? theirs, string path, List<string> clashes)
    {
        if (JsonNode.DeepEquals(mine, theirs))
            return Copy(mine);
        if (JsonNode.DeepEquals(mine, origin))
            return Copy(theirs); // changed only there
        if (JsonNode.DeepEquals(theirs, origin))
            return Copy(mine); // changed only here
        if (mine is JsonObject m && theirs is JsonObject t)
            return MergeObject(origin as JsonObject, m, t, path, clashes);
        clashes.Add(path.Length == 0 ? "version" : path);
        return Copy(mine);
    }

    private static JsonObject MergeObject(JsonObject? origin, JsonObject mine, JsonObject theirs, string path, List<string> clashes)
    {
        var result = new JsonObject();
        IEnumerable<string> keys = mine.Select(p => p.Key)
            .Concat(theirs.Select(p => p.Key))
            .Concat(origin?.Select(p => p.Key) ?? [])
            .Distinct(StringComparer.Ordinal);
        foreach (string key in keys.ToList())
        {
            bool inMine = mine.TryGetPropertyValue(key, out JsonNode? m);
            bool inTheirs = theirs.TryGetPropertyValue(key, out JsonNode? t);
            JsonNode? o = null;
            origin?.TryGetPropertyValue(key, out o);

            // A missing property and an explicit null mean the same here; which one the result keeps follows the side
            // whose value won (both, when they agree).
            JsonNode? value = MergeValue(o, m, t, path.Length == 0 ? key : $"{path}.{key}", clashes);
            bool keep = value is not null
                || (JsonNode.DeepEquals(m, t) ? inMine && inTheirs
                    : JsonNode.DeepEquals(m, o) ? inTheirs
                    : inMine);
            if (keep)
                result[key] = value;
        }
        return result;
    }

    private static JsonNode? Copy(JsonNode? node) => node?.DeepClone();

    private static DateTimeOffset? SavedAt(JsonNode? workspace) =>
        workspace?["savedAt"] is JsonValue v && v.TryGetValue(out string? text) && DateTimeOffset.TryParse(text, out DateTimeOffset at) ? at : null;

    /// <summary>What the user calls the item: a host's or group's name, else its address, else its kind.</summary>
    private static string Label(Item item)
    {
        foreach (string key in new[] { "name", "host", "username" })
        {
            if (item.Data?[key] is JsonValue v && v.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }
        return item.Kind switch
        {
            ItemKinds.Settings => "Defaults for all hosts",
            ItemKinds.KnownHost => "a saved host key",
            ItemKinds.Identity => "an identity",
            _ => "an entry",
        };
    }

    private static string Describe(List<string> clashes)
    {
        List<string> names = clashes.Take(3).ToList();
        string list = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        if (clashes.Count > 3)
            list += $" (and {clashes.Count - 3} more)";
        return clashes.Count == 1 ? $"{list} was" : $"{list} were";
    }
}
