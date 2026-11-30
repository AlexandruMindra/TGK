using System;
using System.Text.Json;

namespace TGK.Core.Models;

/// <summary>
/// Reads and writes the enums of synced entities so that a value added by a newer version survives an older one: the
/// entity keeps the value it does not know as raw JSON and writes it back unchanged (a lenient reader that mapped it
/// to a default would save that default over the newer value). The entity's enum property then holds a placeholder,
/// and the entity says the value is unknown so the client can treat it safely.
/// </summary>
internal static class SyncedEnum
{
    /// <summary>
    /// The member <paramref name="json"/> names (case-insensitive; with <paramref name="allowNumbers"/> also a
    /// defined number, as the default enum reader accepts), or false for anything else.
    /// </summary>
    public static bool TryRead<T>(JsonElement json, bool allowNumbers, out T value) where T : struct, Enum
    {
        value = default;
        switch (json.ValueKind)
        {
            case JsonValueKind.String:
                string? text = json.GetString();
                foreach (T member in Enum.GetValues<T>())
                {
                    if (string.Equals(member.ToString(), text, StringComparison.OrdinalIgnoreCase))
                    {
                        value = member;
                        return true;
                    }
                }
                return false;
            case JsonValueKind.Number when allowNumbers && json.TryGetInt32(out int number) && Enum.IsDefined(typeof(T), number):
                value = (T)Enum.ToObject(typeof(T), number);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A known member as written by the vault's JSON settings (a camelCase string).</summary>
    public static JsonElement Write<T>(T value) where T : struct, Enum =>
        JsonSerializer.SerializeToElement(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));

    /// <summary>
    /// Splits a stored value into the known member (default when unknown) and the raw value to keep (null when known).
    /// </summary>
    public static (T Value, JsonElement? Unknown) Read<T>(JsonElement json, bool allowNumbers) where T : struct, Enum =>
        TryRead(json, allowNumbers, out T value) ? (value, null) : (default, json.Clone());
}
