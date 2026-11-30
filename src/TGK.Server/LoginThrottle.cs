using System;
using System.Collections.Generic;

namespace TGK.Server;

/// <summary>
/// Locks a username for <see cref="LockoutDuration"/>, for one client network only, after <see cref="MaxFailures"/>
/// failed sign-ins from that network within <see cref="LockoutDuration"/>. Unknown usernames are tracked the same way,
/// so a lockout reveals nothing about which accounts exist. In memory only.
/// </summary>
/// <remarks>
/// Failures are counted per (username, client bucket), the bucket being the client's IPv4 address or IPv6 /64
/// (<see cref="Api.ClientBucket"/>). A per-username lock would let anyone who knows a username keep that account locked
/// out forever with a few bad sign-ins every few minutes, from anywhere. Keyed by network, the attacker only locks
/// themselves out. Guessing still stays impractical:
/// <list type="bullet">
/// <item>one network gets <see cref="MaxFailures"/> guesses per username per <see cref="LockoutDuration"/>, and all its
/// auth requests together are capped by the per-IP rate limit (<see cref="ServerOptions.RateLimitPerMinute"/>);</item>
/// <item>every guess costs the attacker the client-side password KDF and the server a PBKDF2 run
/// (<see cref="Store.VerifierIterations"/>), and the expensive endpoints have a global concurrency cap, so even a
/// distributed attacker gets few guesses per second in total;</item>
/// <item>the password alone is not enough: every sign-in also needs a fresh TOTP code, and a wrong code counts as a
/// failure too.</item>
/// </list>
/// </remarks>
public sealed class LoginThrottle(TimeProvider clock, int maxEntries = LoginThrottle.DefaultMaxEntries)
{
    public const int MaxFailures = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    public const int DefaultMaxEntries = 10_000;

    private sealed class Entry(string key)
    {
        public readonly string Key = key;
        public int Failures;
        public DateTimeOffset WindowStart;
        public DateTimeOffset LockedUntil;
    }

    // Least recently failed first: when full, the oldest entries are evicted (never all of them at once).
    private readonly LinkedList<Entry> _order = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int Count
    {
        get { lock (_entries) return _entries.Count; }
    }

    public bool IsLocked(string username, string clientBucket)
    {
        lock (_entries)
            return _entries.TryGetValue(Key(username, clientBucket), out var node) && node.Value.LockedUntil > clock.GetUtcNow();
    }

    public void RecordFailure(string username, string clientBucket)
    {
        var now = clock.GetUtcNow();
        string key = Key(username, clientBucket);
        lock (_entries)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _order.Remove(node);
            }
            else
            {
                while (_entries.Count >= maxEntries)
                {
                    _entries.Remove(_order.First!.Value.Key);
                    _order.RemoveFirst();
                }
                node = new LinkedListNode<Entry>(new Entry(key));
                _entries[key] = node;
            }
            _order.AddLast(node);

            var entry = node.Value;
            if (now >= entry.WindowStart + LockoutDuration) // counts expire: only failures within one window add up
            {
                entry.Failures = 0;
                entry.WindowStart = now;
            }
            if (++entry.Failures >= MaxFailures)
            {
                entry.Failures = 0;
                entry.WindowStart = now;
                entry.LockedUntil = now + LockoutDuration;
            }
        }
    }

    public void Reset(string username, string clientBucket)
    {
        lock (_entries)
        {
            if (_entries.Remove(Key(username, clientBucket), out var node))
                _order.Remove(node);
        }
    }

    private static string Key(string username, string clientBucket) => username + "\n" + clientBucket;
}
