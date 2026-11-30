namespace TGK.Protocol;

public static class ProtocolConstants
{
    public const string ServerName = "tgk-server";

    /// <summary>
    /// The protocol this code speaks. 2: pushes carry the revision each change was based on (conflicts are reported
    /// instead of overwritten), <c>GET /api/vault/manifest</c>, and every request names its protocol in <see cref="Header"/>.
    /// </summary>
    public const int Version = 2;

    /// <summary>The oldest client protocol a server accepts (older clients would overwrite other devices' edits).</summary>
    public const int MinClientVersion = 2;

    /// <summary>The oldest server protocol a client syncs with.</summary>
    public const int MinServerVersion = 2;

    /// <summary>Request header with the client's protocol version (absent: a client from before protocol 2).</summary>
    public const string Header = "X-TGK-Protocol";

    public const int MaxChangesPerRequest = 500;

    /// <summary>Largest sealed item payload, in bytes (after base64 decoding).</summary>
    public const int MaxItemBytes = 256 * 1024;

    public const int MaxRequestBytes = 8 * 1024 * 1024;
    public const int MaxItemIdLength = 64;
}
