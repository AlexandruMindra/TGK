using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using TGK.Protocol;
using TGK.Protocol.Dtos;

namespace TGK.Server;

/// <summary>
/// Turns away clients older than <see cref="ProtocolConstants.MinClientVersion"/>: they push without base revisions,
/// so they would silently overwrite what other devices changed. <c>/api/info</c> stays open to every client, so an old
/// one can still read the server's name and say why it is refused.
/// </summary>
internal static class ProtocolGate
{
    public static Task Check(HttpContext context, Func<Task> next)
    {
        PathString path = context.Request.Path;
        if (!path.StartsWithSegments("/api") || path.Equals("/api/info", StringComparison.OrdinalIgnoreCase))
            return next();
        if (int.TryParse(context.Request.Headers[ProtocolConstants.Header], out int version) && version >= ProtocolConstants.MinClientVersion)
            return next();
        return Api.Error(StatusCodes.Status426UpgradeRequired, ErrorCodes.ClientOutdated,
                "This server needs a newer version of TGK: update the app on this device to sync.")
            .ExecuteAsync(context);
    }
}
