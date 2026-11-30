namespace TGK.Protocol.Dtos;

/// <summary>
/// <c>GET /api/info</c> (needs no protocol header, so any client can learn why it is refused).
/// <see cref="MinClientProtocol"/> is the oldest client protocol the server accepts; servers before protocol 2 do not
/// send it.
/// </summary>
public sealed record InfoResponse(string Name, string Version, int Protocol, bool RegistrationOpen, int MinClientProtocol = 1);
