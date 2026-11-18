using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Slows down guessing of bearer tokens at the deploy proxy. Only FAILED attempts are charged (a legitimate CLI that is signed in is never throttled by this):
/// each failure from a client address takes one permit of a sliding window (<see cref="PermitLimit"/> per minute, the same figure as the Gateway's
/// "sensitive" per-IP policy); once the window is exhausted that address is refused with 429 BEFORE any token is looked up, until the window slides.
/// The address is the connection's remote address as the Gateway's trusted-proxy configuration resolved it.
/// </summary>
public sealed class BearerFailureLimiter : IDisposable
{
    public const int PermitLimit = 20;

    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxIdleAge = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, SlidingWindowRateLimiter> _limiters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _lastAccess = new(StringComparer.Ordinal);
    private readonly Timer _pruneTimer;

    public BearerFailureLimiter() => _pruneTimer = new Timer(_ => Prune(MaxIdleAge), null, PruneInterval, PruneInterval);

    private SlidingWindowRateLimiter For(string client)
    {
        _lastAccess[client] = Environment.TickCount64;
        return _limiters.GetOrAdd(client, _ => new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
        {
            PermitLimit = PermitLimit,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
    }

    /// <summary>True when this client has used up its failure budget: refuse without looking at the token.</summary>
    public bool IsBlocked(string client) => For(client).GetStatistics()?.CurrentAvailablePermits <= 0;

    /// <summary>Charges one failed attempt to this client.</summary>
    public void RecordFailure(string client) => For(client).AttemptAcquire().Dispose();

    internal void Prune(TimeSpan maxIdleAge)
    {
        var now = Environment.TickCount64;
        foreach (var (client, last) in _lastAccess)
            if (now - last > (long)maxIdleAge.TotalMilliseconds && _lastAccess.TryRemove(client, out _) && _limiters.TryRemove(client, out var removed))
                removed.Dispose();
    }

    public void Dispose()
    {
        _pruneTimer.Dispose();
        foreach (var limiter in _limiters.Values) limiter.Dispose();
        _limiters.Clear();
    }
}
