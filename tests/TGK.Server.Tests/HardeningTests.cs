using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TGK.Protocol.Dtos;
using Xunit;

namespace TGK.Server.Tests;

/// <summary>A server on a new database, left as it starts: self-registration closed.</summary>
public sealed class ClosedRegistrationFixture() : ServerFixture(openRegistration: false);

public sealed class ClosedRegistrationTests(ClosedRegistrationFixture server) : IClassFixture<ClosedRegistrationFixture>
{
    [Fact]
    public async Task NewDatabase_StartsWithRegistrationClosed_InvitesStillWork()
    {
        Assert.False((await (await server.Client().GetAsync("/api/info")).ReadAsync<InfoResponse>()).RegistrationOpen);
        await (await server.TryRegisterAsync("walk-in")).Response.AssertErrorAsync(HttpStatusCode.Forbidden, ErrorCodes.RegistrationClosed);

        string code = server.Store.CreateInvite("invited-one");
        var user = await server.RegisterAsync("invited-one", code);
        await server.SignInAsync(user);
    }

    [Fact]
    public void ExistingDatabase_KeepsItsSetting()
    {
        string path = Path.Combine(Path.GetTempPath(), "tgk-server-tests", Guid.NewGuid().ToString("N"), "tgk.db");
        try
        {
            var store = new Store(new Db(path), TimeProvider.System);
            Assert.False(store.RegistrationOpen);
            store.RegistrationOpen = true;
            Assert.True(new Store(new Db(path), TimeProvider.System).RegistrationOpen); // reopening does not reset it
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
        }
    }
}

public sealed class LoginThrottleTests
{
    private readonly TestClock _clock = new();

    [Fact]
    public void Lockout_IsPerUsernameAndClientNetwork()
    {
        var throttle = new LoginThrottle(_clock);
        for (int i = 0; i < LoginThrottle.MaxFailures; i++)
            throttle.RecordFailure("alice", "198.51.100.7");
        Assert.True(throttle.IsLocked("ALICE", "198.51.100.7"));
        Assert.False(throttle.IsLocked("alice", "203.0.113.9"));
        Assert.False(throttle.IsLocked("bob", "198.51.100.7"));

        _clock.Advance(LoginThrottle.LockoutDuration);
        Assert.False(throttle.IsLocked("alice", "198.51.100.7"));
    }

    [Fact]
    public void FailureCounts_ExpireAfterTheWindow()
    {
        var throttle = new LoginThrottle(_clock);
        for (int i = 0; i < LoginThrottle.MaxFailures - 1; i++)
            throttle.RecordFailure("alice", "net");
        _clock.Advance(LoginThrottle.LockoutDuration);
        throttle.RecordFailure("alice", "net"); // starts a new count instead of locking
        Assert.False(throttle.IsLocked("alice", "net"));

        for (int i = 0; i < LoginThrottle.MaxFailures - 1; i++)
            throttle.RecordFailure("alice", "net");
        Assert.True(throttle.IsLocked("alice", "net"));
    }

    [Fact]
    public void WhenFull_OnlyTheOldestEntriesAreEvicted()
    {
        var throttle = new LoginThrottle(_clock, maxEntries: 3);
        throttle.RecordFailure("old-1", "net");
        throttle.RecordFailure("old-2", "net");
        for (int i = 0; i < LoginThrottle.MaxFailures - 1; i++)
            throttle.RecordFailure("victim", "attacker");

        throttle.RecordFailure("new", "net"); // evicts old-1 only
        Assert.Equal(3, throttle.Count);
        throttle.RecordFailure("victim", "attacker"); // its count survived: this is the fifth failure
        Assert.True(throttle.IsLocked("victim", "attacker"));

        for (int i = 0; i < 2; i++)
            throttle.RecordFailure("filler-" + i, "net"); // pushes out old-2 and new, not the most recent
        Assert.Equal(3, throttle.Count);
        Assert.True(throttle.IsLocked("victim", "attacker"));
    }
}

public sealed class ClientBucketTests
{
    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")] // IPv4-mapped IPv6 is the IPv4 client
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    [InlineData("::1", "::/64")]
    public void IPv6_IsKeyedByItsSlash64(string address, string bucket) =>
        Assert.Equal(bucket, Api.ClientBucket(IPAddress.Parse(address)));

    [Fact]
    public void NoAddress_IsOneBucket() => Assert.Equal("unknown", Api.ClientBucket((IPAddress?)null));

    [Fact]
    public void KestrelLimits_DropSlowAndIdleClients()
    {
        var limits = new KestrelServerLimits();
        ServerApp.ConfigureLimits(limits);
        Assert.Equal(TGK.Protocol.ProtocolConstants.MaxRequestBytes, limits.MaxRequestBodySize);
        Assert.InRange(limits.RequestHeadersTimeout, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
        Assert.InRange(limits.KeepAliveTimeout, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
        Assert.NotNull(limits.MinRequestBodyDataRate);
        Assert.NotNull(limits.MinResponseDataRate);
    }
}

/// <summary>One auth request at a time and one waiting, so the concurrency gate can be filled from a test.</summary>
public sealed class SingleAuthSlotFixture : ServerFixture
{
    protected override int MaxConcurrentAuth => 1;

    protected override int AuthQueueLimit => 1;

    protected override TimeSpan AuthQueueTimeout => TimeSpan.FromSeconds(2);
}

public sealed class AuthConcurrencyTests(SingleAuthSlotFixture server) : IClassFixture<SingleAuthSlotFixture>
{
    private AuthConcurrencyGate Gate => server.Services.GetRequiredService<AuthConcurrencyGate>();

    [Fact]
    public async Task Busy_AuthEndpointsQueueBriefly_ThenAnswer503WithRetryAfter()
    {
        var client = server.Client();
        using (var held = Gate.Limiter.AttemptAcquire())
        {
            Assert.True(held.IsAcquired);
            var queued = client.PostJsonAsync("/api/prelogin", new PreloginRequest("someone"));
            await Task.Delay(50);
            var overflow = await client.PostJsonAsync("/api/login", new LoginRequest("someone", new byte[32], "d", "p")); // queue full
            Assert.Equal(HttpStatusCode.ServiceUnavailable, overflow.StatusCode);
            Assert.True(overflow.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            Assert.Equal("server_busy", (await overflow.ReadAsync<ErrorResponse>()).Error);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/info")).StatusCode); // other endpoints are not gated

            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await queued).StatusCode); // waited too long for the held slot
        }
        Assert.Equal(HttpStatusCode.OK, (await client.PostJsonAsync("/api/prelogin", new PreloginRequest("someone"))).StatusCode);
    }

    [Fact]
    public async Task QueuedRequest_RunsWhenASlotFrees()
    {
        var held = Gate.Limiter.AttemptAcquire();
        Assert.True(held.IsAcquired);
        var queued = server.Client().PostJsonAsync("/api/prelogin", new PreloginRequest("someone"));
        await Task.Delay(50);
        Assert.False(queued.IsCompleted);
        held.Dispose();
        Assert.Equal(HttpStatusCode.OK, (await queued).StatusCode);
    }
}

public sealed class PerNetworkRateLimitFixture : ServerFixture
{
    protected override int RateLimit => 2;
}

public sealed class PerNetworkRateLimitTests(PerNetworkRateLimitFixture server) : IClassFixture<PerNetworkRateLimitFixture>
{
    [Fact]
    public async Task IPv6Clients_ShareTheLimitOfTheirSlash64()
    {
        Assert.Equal(HttpStatusCode.OK, (await Prelogin("2001:db8:1:2::1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Prelogin("2001:db8:1:2::2")).StatusCode);
        await (await Prelogin("2001:db8:1:2:abcd::9")).AssertErrorAsync(HttpStatusCode.TooManyRequests, ErrorCodes.RateLimited);
        Assert.Equal(HttpStatusCode.OK, (await Prelogin("2001:db8:1:3::1")).StatusCode); // another /64
    }

    [Fact]
    public async Task IPv4MappedClients_ShareTheLimitOfTheIPv4Address()
    {
        Assert.Equal(HttpStatusCode.OK, (await Prelogin("198.51.100.20")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Prelogin("::ffff:198.51.100.20")).StatusCode);
        await (await Prelogin("198.51.100.20")).AssertErrorAsync(HttpStatusCode.TooManyRequests, ErrorCodes.RateLimited);
        Assert.Equal(HttpStatusCode.OK, (await Prelogin("198.51.100.21")).StatusCode);
    }

    private Task<System.Net.Http.HttpResponseMessage> Prelogin(string ip) =>
        server.Client(ip: ip).PostJsonAsync("/api/prelogin", new PreloginRequest("someone"));
}
