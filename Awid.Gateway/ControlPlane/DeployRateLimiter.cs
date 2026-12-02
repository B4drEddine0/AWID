using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Per-user rate limiters for the Deploy API's heavy operations: container creation and in-place updates (both pull an image and start a container).
/// Each is limited to 5 per minute per user with a sliding window, and each has its OWN budget: a burst of updates does not use up the creates and the other way round.
/// (Deletes are not limited here: they release resources and are idempotent.) Used by <see cref="DeployProxy"/> to prevent resource exhaustion during the beta period.
/// </summary>
public sealed class DeployRateLimiter : IDisposable
{
    private enum Kind { Create, Update, Domain }

    private readonly ConcurrentDictionary<(Guid UserId, Kind Kind), SlidingWindowRateLimiter> _limiters = new();
    private readonly ConcurrentDictionary<(Guid UserId, Kind Kind), long> _lastAccess = new();
    private readonly Timer _pruneTimer;

    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxIdleAge = TimeSpan.FromMinutes(10);

    /// <summary>The permits per user per minute, for creates and for updates.</summary>
    public const int PermitsPerMinute = 5;

    /// <summary>The permits per user per minute for custom-domain claims and DNS checks (each check is several public DNS lookups).</summary>
    public const int DomainPermitsPerMinute = 10;

    public DeployRateLimiter()
    {
        _pruneTimer = new Timer(_ => Prune(MaxIdleAge), null, PruneInterval, PruneInterval);
    }

    /// <summary>
    /// Attempts to acquire a lease for a container create operation.
    /// Returns a lease that must be disposed. If <see cref="RateLimitLease.IsAcquired"/> is false,
    /// the caller must return 429 to the client.
    /// </summary>
    public RateLimitLease TryAcquireForCreate(Guid userId) => TryAcquire(userId, Kind.Create);

    /// <summary>
    /// Attempts to acquire a lease for an in-place update (PUT). One budget per user, whichever deployment is updated (the cost is the pull and the restart, not the deployment).
    /// Same contract as <see cref="TryAcquireForCreate"/>.
    /// </summary>
    public RateLimitLease TryAcquireForUpdate(Guid userId) => TryAcquire(userId, Kind.Update);

    /// <summary>A custom-domain claim or DNS check (<c>POST .../domains</c>, <c>POST .../domains/{id}/verify</c>). Its own budget per user.</summary>
    public RateLimitLease TryAcquireForDomain(Guid userId) => TryAcquire(userId, Kind.Domain);

    private RateLimitLease TryAcquire(Guid userId, Kind kind)
    {
        var key = (userId, kind);
        var limiter = _limiters.GetOrAdd(key, _ => new SlidingWindowRateLimiter(
            new SlidingWindowRateLimiterOptions
            {
                PermitLimit = kind == Kind.Domain ? DomainPermitsPerMinute : PermitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6, // 10-second buckets
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0, // No queuing — reject immediately when over limit
            }));

        _lastAccess[key] = Environment.TickCount64;

        return limiter.AttemptAcquire();
    }

    /// <summary>
    /// Removes per-user limiters that have not been accessed within <paramref name="maxIdleAge"/>.
    /// Thread-safe: concurrent calls and concurrent acquisitions are handled
    /// gracefully via <see cref="ConcurrentDictionary{TKey,TValue}.TryRemove(TKey,out TValue)"/>.
    /// </summary>
    internal void Prune(TimeSpan maxIdleAge)
    {
        var now = Environment.TickCount64;
        var thresholdMs = (long)maxIdleAge.TotalMilliseconds;

        foreach (var (key, lastTick) in _lastAccess)
        {
            if (now - lastTick > thresholdMs)
            {
                // Remove the last-access entry first; if another thread races in with a new
                // acquisition it will simply re-add both entries.
                if (_lastAccess.TryRemove(key, out _)
                    && _limiters.TryRemove(key, out var removed))
                {
                    removed.Dispose();
                }
            }
        }
    }

    public void Dispose()
    {
        _pruneTimer.Dispose();
        foreach (var limiter in _limiters.Values)
            limiter.Dispose();
        _limiters.Clear();
    }
}
