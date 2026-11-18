using System.Collections.Concurrent;
using System.Threading.RateLimiting;

namespace Awid.Gateway.ControlPlane;

/// <summary>
/// Per-user rate limiter for the Deploy API's container creation endpoint.
/// Limits each user to 5 container creates per minute using a sliding-window algorithm.
/// Used by <see cref="DeployProxy"/> to prevent resource exhaustion during the beta period.
/// </summary>
public sealed class DeployRateLimiter : IDisposable
{
    private readonly ConcurrentDictionary<Guid, SlidingWindowRateLimiter> _limiters = new();
    private readonly ConcurrentDictionary<Guid, long> _lastAccess = new();
    private readonly Timer _pruneTimer;

    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxIdleAge = TimeSpan.FromMinutes(10);

    public DeployRateLimiter()
    {
        _pruneTimer = new Timer(_ => Prune(MaxIdleAge), null, PruneInterval, PruneInterval);
    }

    /// <summary>
    /// Attempts to acquire a lease for a container create operation.
    /// Returns a lease that must be disposed. If <see cref="RateLimitLease.IsAcquired"/> is false,
    /// the caller must return 429 to the client.
    /// </summary>
    public RateLimitLease TryAcquireForCreate(Guid userId)
    {
        var limiter = _limiters.GetOrAdd(userId, _ => new SlidingWindowRateLimiter(
            new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6, // 10-second buckets
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0, // No queuing — reject immediately when over limit
            }));

        _lastAccess[userId] = Environment.TickCount64;

        return limiter.AttemptAcquire();
    }

    /// <summary>
    /// Removes per-user limiters that have not been accessed within <paramref name="maxIdleAge"/>.
    /// Thread-safe: concurrent calls and concurrent <see cref="TryAcquireForCreate"/> calls are handled
    /// gracefully via <see cref="ConcurrentDictionary{TKey,TValue}.TryRemove(TKey,out TValue)"/>.
    /// </summary>
    internal void Prune(TimeSpan maxIdleAge)
    {
        var now = Environment.TickCount64;
        var thresholdMs = (long)maxIdleAge.TotalMilliseconds;

        foreach (var (userId, lastTick) in _lastAccess)
        {
            if (now - lastTick > thresholdMs)
            {
                // Remove the last-access entry first; if another thread races in with a new
                // TryAcquireForCreate it will simply re-add both entries.
                if (_lastAccess.TryRemove(userId, out _)
                    && _limiters.TryRemove(userId, out var removed))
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
