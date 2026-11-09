using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Awid.ControlPlane.Services;

/// <summary>
/// In-process, per-email rate limiter for password-reset requests.
///
/// Uses SHA-256 of the normalized email address as the partition key so raw addresses
/// never appear in memory, logs, or partition keys.
///
/// <para><b>Limitations:</b> This limiter is process-local and resets on application restart.
/// It is a secondary defence layered on top of the IP-level rate limit (AuthPolicy) and the
/// database-level cooldown (partial unique index on unconsumed tokens). Multi-process deployments
/// maintain independent counters — no distributed coordination is performed.</para>
/// </summary>
public sealed class PasswordResetEmailLimiter
{
    private readonly int _permitsPerWindow;
    private readonly TimeSpan _window;

    // Keys are SHA-256 hex hashes of normalized email addresses (never raw email).
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _buckets = new();

    public PasswordResetEmailLimiter(IOptions<ControlPlaneOptions> options)
    {
        _permitsPerWindow = options.Value.PasswordResetEmailRequestsPerHour;
        _window = TimeSpan.FromHours(1);
    }

    /// <summary>
    /// Returns <c>true</c> if the request should proceed; <c>false</c> if the per-email
    /// hourly limit has been exceeded.
    ///
    /// <para><paramref name="normalizedEmail"/> MUST already be normalized (e.g. via
    /// <c>AccountService.NormalizeEmail</c>) before calling this method.
    /// The email is hashed immediately — the plaintext value is never stored in the limiter.</para>
    ///
    /// <para>Callers MUST NOT reveal a <c>false</c> result to the HTTP client —
    /// always return the same generic 200 response to preserve enumeration resistance.</para>
    /// </summary>
    public bool TryAcquire(string normalizedEmail)
    {
        var key = HashEmail(normalizedEmail);
        var now = DateTimeOffset.UtcNow;
        var windowStart = now - _window;

        var bucket = _buckets.GetOrAdd(key, _ => []);
        lock (bucket)
        {
            // Slide the window: discard timestamps older than the window boundary.
            bucket.RemoveAll(t => t < windowStart);
            if (bucket.Count >= _permitsPerWindow)
                return false;
            bucket.Add(now);
            return true;
        }
    }

    /// <summary>
    /// Returns the hex-encoded SHA-256 hash of <paramref name="normalizedEmail"/>.
    /// Used as the rate-limit partition key so raw email addresses never appear in internal state.
    /// </summary>
    internal static string HashEmail(string normalizedEmail) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedEmail)));
}
