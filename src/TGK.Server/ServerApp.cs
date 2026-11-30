using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using KestrelServerLimits = Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerLimits;
using MinDataRate = Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TGK.Protocol;
using TGK.Protocol.Dtos;
using TGK.Server.Endpoints;

namespace TGK.Server;

public sealed class ServerOptions
{
    public const string DefaultUrls = "http://127.0.0.1:5080";
    public const int DefaultRateLimit = 20;
    public static readonly string DefaultDbPath = Path.Combine("data", "tgk.db");

    public string DbPath { get; init; } = DefaultDbPath;
    public string Urls { get; init; } = DefaultUrls;
    public string? CertPath { get; init; }
    public string? CertPassword { get; init; }

    /// <summary>Honour X-Forwarded-For/Proto from a reverse proxy on loopback (and on <see cref="KnownProxies"/>).</summary>
    public bool TrustProxy { get; init; }

    /// <summary>
    /// Addresses or networks (<c>192.168.1.10</c>, <c>10.0.0.0/24</c>) of reverse proxies on other machines whose
    /// X-Forwarded-For/Proto are honoured too, e.g. HAProxy in front of a container. Implies <see cref="TrustProxy"/>.
    /// </summary>
    public IReadOnlyList<string> KnownProxies { get; init; } = [];

    /// <summary>Requests per minute per client IP to prelogin, login, register and password change (together).</summary>
    public int RateLimitPerMinute { get; init; } = DefaultRateLimit;

    /// <summary>Per-account vault limits; tombstones count as items. A push that would exceed them is refused.</summary>
    public long MaxItemsPerUser { get; init; } = 50_000;

    public long MaxVaultBytesPerUser { get; init; } = 64 * 1024 * 1024;

    /// <summary>Roughly how much item data one <c>GET /api/vault</c> returns before the client has to ask for the next page.</summary>
    public long PullPageBytes { get; init; } = Store.DefaultPullPageBytes;

    /// <summary>
    /// Prelogin, login, register and password change requests handled at once, from all clients together (the last three
    /// run ~100k PBKDF2 rounds each), so that a flood from many addresses cannot take all CPUs.
    /// </summary>
    public int MaxConcurrentAuth { get; init; } = Environment.ProcessorCount;

    /// <summary>Auth requests that may wait for a free slot; more are refused with 503 and <c>Retry-After</c>.</summary>
    public int AuthQueueLimit { get; init; } = 2 * Environment.ProcessorCount;

    /// <summary>How long a queued auth request waits for a slot before it is refused with 503.</summary>
    public TimeSpan AuthQueueTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>The global concurrency limit on the expensive auth endpoints (<see cref="ServerOptions.MaxConcurrentAuth"/>).</summary>
public sealed class AuthConcurrencyGate(ServerOptions options) : IDisposable
{
    public ConcurrencyLimiter Limiter { get; } = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = Math.Max(1, options.MaxConcurrentAuth),
        QueueLimit = Math.Max(0, options.AuthQueueLimit),
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });

    public TimeSpan QueueTimeout => options.AuthQueueTimeout;

    public void Dispose() => Limiter.Dispose();
}

/// <summary>The caller's session, set by the session middleware on endpoints that require one.</summary>
public sealed record AuthSession(string SessionId, string UserId, string Username)
{
    public static ValueTask<AuthSession?> BindAsync(HttpContext context) => ValueTask.FromResult(context.Features.Get<AuthSession>());
}

/// <summary>Endpoint metadata: the request needs a valid bearer session.</summary>
public sealed class RequiresSession;

public static class Api
{
    public static IResult Error(int status, string code, string message) =>
        Results.Json(new ErrorResponse(code, message), statusCode: status);

    public static IResult Invalid(string message) => Error(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, message);

    public static Task WriteError(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ErrorResponse(code, message));
    }

    public static string? ClientIp(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        return ip is null ? null : (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
    }

    /// <summary>The key of per-client limits (rate limit, sign-in lockout): see <see cref="ClientBucket(IPAddress?)"/>.</summary>
    public static string ClientBucket(HttpContext context) => ClientBucket(context.Connection.RemoteIpAddress);

    /// <summary>
    /// An IPv4 address as is (also when IPv4-mapped IPv6), an IPv6 address by its /64 network: one subscriber usually
    /// gets a whole /64, so keying single IPv6 addresses would let anyone bypass the per-client limits by rotating them.
    /// </summary>
    public static string ClientBucket(IPAddress? ip)
    {
        if (ip is null)
            return "unknown";
        if (ip.IsIPv4MappedToIPv6)
            return ip.MapToIPv4().ToString();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
            return ip.ToString();
        byte[] bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}

public static class ServerApp
{
    public const string AuthRateLimitPolicy = "auth";

    /// <summary>Body limit for everything but <c>POST /api/vault</c>.</summary>
    private const long SmallBodyLimit = 64 * 1024;

    public static void Run(ServerOptions options, string[] hostArgs) => Build(options, hostArgs).Run();

    /// <param name="hostArgs">Extra <c>--Key=Value</c> ASP.NET configuration (the test host passes its settings this way).</param>
    public static WebApplication Build(ServerOptions options, string[] hostArgs)
    {
        // No reloading of appsettings files on change: it watches the content root, the working directory, recursively;
        // under systemd that is "/", and watching the whole file system takes minutes and hundreds of MB before
        // the server listens. tgk-server takes its settings from the command line and the environment only.
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false", .. hostArgs]);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.UseUtcTimestamp = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ ";
        });
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var certificate = options.CertPath is null ? null : X509CertificateLoader.LoadPkcs12FromFile(options.CertPath, options.CertPassword);
        builder.WebHost.UseUrls(options.Urls);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            ConfigureLimits(kestrel.Limits);
            if (certificate is not null)
                kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate);
        });

        var services = builder.Services;
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new Db(sp.GetRequiredService<ServerOptions>().DbPath));
        services.AddSingleton<Store>();
        services.AddSingleton(sp => new LoginThrottle(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<AuthConcurrencyGate>();
        services.ConfigureHttpJsonOptions(o => ProtocolJson.Apply(o.SerializerOptions));
        // Malformed bodies throw BadHttpRequestException, which HandleErrors turns into a JSON error.
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (context, _) => new ValueTask(Api.WriteError(context.HttpContext, StatusCodes.Status429TooManyRequests,
                ErrorCodes.RateLimited, "Too many requests. Try again in a minute."));
            o.AddPolicy(AuthRateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
                Api.ClientBucket(context),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = context.RequestServices.GetRequiredService<ServerOptions>().RateLimitPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                }));
        });

        var app = builder.Build();
        options = app.Services.GetRequiredService<ServerOptions>(); // tests replace the registered options
        var db = app.Services.GetRequiredService<Db>();
        app.Logger.LogInformation("Database {Path}{New}; registration {Registration}", db.Path, db.IsNew ? " (created)" : "",
            app.Services.GetRequiredService<Store>().RegistrationOpen ? "open" : "closed");
        bool trustProxy = options.TrustProxy || options.KnownProxies.Count > 0;
        if (trustProxy)
            app.Logger.LogInformation("Forwarded headers trusted from loopback{Proxies}",
                options.KnownProxies.Count == 0 ? "" : " and " + string.Join(", ", options.KnownProxies));
        if (!trustProxy && options.Urls.Split(';').Any(IsPublicPlainHttp))
            app.Logger.LogWarning("Serving plain HTTP on a non-loopback address; clients refuse it. Use --cert, or a TLS reverse proxy with --trust-proxy.");

        app.Use(HandleErrors);
        if (trustProxy)
            app.UseForwardedHeaders(ForwardedOptions(options.KnownProxies));
        app.Use(WarnAboutUntrustedProxy(app.Logger));
        app.Use(LimitBodySize);
        app.Use(ProtocolGate.Check);
        app.UseRouting();
        app.UseRateLimiter();
        app.Use(RequireSession);
        app.Use(LimitAuthConcurrency);

        var api = app.MapGroup("/api");
        var authenticated = api.MapGroup("").WithMetadata(new RequiresSession());
        AccountEndpoints.Map(api, authenticated);
        SessionEndpoints.Map(authenticated);
        VaultEndpoints.Map(authenticated);
        app.MapFallback(() => Api.Error(StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found."));
        return app;
    }

    /// <summary>
    /// Connection limits for a server on the internet: slow or idle clients (slowloris) are dropped instead of
    /// holding connections open. HAProxy in front has its own timeouts; these protect a directly exposed server too.
    /// </summary>
    internal static void ConfigureLimits(KestrelServerLimits limits)
    {
        limits.MaxRequestBodySize = ProtocolConstants.MaxRequestBytes;
        limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        limits.KeepAliveTimeout = TimeSpan.FromSeconds(75);
        limits.MaxRequestHeadersTotalSize = 32 * 1024;
        limits.MaxRequestLineSize = 8 * 1024;
        limits.MinRequestBodyDataRate = new MinDataRate(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(5));
        limits.MinResponseDataRate = new MinDataRate(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(5));
    }

    /// <summary>Forwarded headers are honoured from loopback (the defaults) and from <paramref name="knownProxies"/>.</summary>
    /// <summary>
    /// Logs (once per peer) a request that still carries <c>X-Forwarded-For</c> after the forwarded-headers step: a proxy
    /// this server does not trust. Behind it every client has the proxy's address, so they share one rate limit and one
    /// lockout: the admin should pass <c>--known-proxy</c>.
    /// </summary>
    private static Func<HttpContext, Func<Task>, Task> WarnAboutUntrustedProxy(ILogger logger)
    {
        var warned = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        return (context, next) =>
        {
            if (context.Request.Headers.ContainsKey("X-Forwarded-For") && context.Connection.RemoteIpAddress is { } peer
                && warned.Count < 64 && warned.TryAdd(peer.ToString(), true))
            {
                logger.LogWarning("Requests from {Peer} carry X-Forwarded-For, but that proxy is not trusted: all its clients share one address " +
                    "(one rate limit, one lockout). If it is your reverse proxy, start tgk-server with --known-proxy {Peer}.", peer, peer);
            }
            return next();
        };
    }

    internal static ForwardedHeadersOptions ForwardedOptions(IReadOnlyList<string> knownProxies)
    {
        var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        foreach (string proxy in knownProxies)
        {
            if (IPAddress.TryParse(proxy, out IPAddress? address))
                forwarded.KnownProxies.Add(address);
            else
                forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy));
        }
        return forwarded;
    }

    /// <summary>Splits a <c>--known-proxy</c> value (addresses or networks separated by commas, semicolons or spaces); null if one is not valid.</summary>
    public static List<string>? ParseProxies(string value)
    {
        var proxies = new List<string>();
        foreach (string part in value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IPAddress.TryParse(part, out _) && !System.Net.IPNetwork.TryParse(part, out _))
                return null;
            proxies.Add(part);
        }
        return proxies;
    }

    private static bool IsPublicPlainHttp(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback;

    private static async Task HandleErrors(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException e) when (!context.Response.HasStarted)
        {
            // Generic messages on purpose: the framework's own mention .NET types and parameters. The JSON path is enough.
            if (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
                await Api.WriteError(context, e.StatusCode, ErrorCodes.PayloadTooLarge, "Request body too large.");
            else
                await Api.WriteError(context, StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                    e.InnerException is JsonException { Path: { Length: > 1 } path }
                        ? $"The request body is not valid (at {path})." : "The request body is missing or not valid.");
        }
        catch (Exception e) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServerApp))
                .LogError(e, "Unhandled error in {Method} {Path}", context.Request.Method, context.Request.Path);
            await Api.WriteError(context, StatusCodes.Status500InternalServerError, "server_error", "Internal server error.");
        }
    }

    private static Task LimitBodySize(HttpContext context, RequestDelegate next)
    {
        long limit = context.Request.Path.StartsWithSegments("/api/vault") ? ProtocolConstants.MaxRequestBytes : SmallBodyLimit;
        if (context.Request.ContentLength > limit)
            return Api.WriteError(context, StatusCodes.Status413PayloadTooLarge, ErrorCodes.PayloadTooLarge, "Request body too large.");
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit; // enforced by Kestrel for chunked bodies
        return next(context);
    }

    /// <summary>
    /// Admits at most <see cref="ServerOptions.MaxConcurrentAuth"/> requests to the auth endpoints (those under the
    /// auth rate limit policy) at a time, with a short queue; the rest get 503 with <c>Retry-After</c>. Runs after the
    /// per-IP rate limiter, so one client cannot fill the queue on its own.
    /// </summary>
    private static async Task LimitAuthConcurrency(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName != AuthRateLimitPolicy)
        {
            await next(context);
            return;
        }

        var gate = context.RequestServices.GetRequiredService<AuthConcurrencyGate>();
        RateLimitLease? lease = null;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted))
        {
            timeout.CancelAfter(gate.QueueTimeout);
            try
            {
                lease = await gate.Limiter.AcquireAsync(1, timeout.Token);
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                // waited too long in the queue
            }
        }
        using (lease)
        {
            if (lease is not { IsAcquired: true })
            {
                context.Response.Headers.RetryAfter = "5";
                await Api.WriteError(context, StatusCodes.Status503ServiceUnavailable, "server_busy", "The server is busy. Try again in a few seconds.");
                return;
            }
            await next(context);
        }
    }

    private static Task RequireSession(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<RequiresSession>() is null)
            return next(context);

        const string prefix = "Bearer ";
        string? header = context.Request.Headers.Authorization;
        var session = header is not null && header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? context.RequestServices.GetRequiredService<Store>().Authenticate(header[prefix.Length..].Trim(), Api.ClientIp(context))
            : null;
        if (session is null)
            return Api.WriteError(context, StatusCodes.Status401Unauthorized, ErrorCodes.Unauthorized, "Not signed in, or the session expired or was revoked.");

        context.Features.Set(session);
        return next(context);
    }
}
