using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Tunnels;

/// <summary>
/// Admission rules for anonymous tunnels that are not about the registry itself: which client networks may open
/// them, how often, and which recently used subdomains are quarantined. Concurrency limits live in
/// <see cref="TunnelRegistry.TryRegister"/> so they are checked atomically with the registration.
/// All state is in memory; a gateway restart drops every tunnel anyway.
/// </summary>
public sealed class AnonymousTunnelPolicy : IDisposable
{
    private const int MaxQuarantinedSubdomains = 100_000;

    private readonly AnonymousTunnelOptions _options;
    private readonly TimeProvider _clock;
    private readonly IPNetwork[] _blockedNetworks;
    private readonly ConcurrentDictionary<string, byte> _blockedSources = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _quarantine = new(StringComparer.OrdinalIgnoreCase);
    private readonly PartitionedRateLimiter<string> _creations;

    public AnonymousTunnelPolicy(IOptions<GatewayOptions> options, TimeProvider clock)
    {
        _options = options.Value.AnonymousTunnels;
        _clock = clock;
        _blockedNetworks = [.. _options.BlockedNetworks.Select(IPNetwork.Parse)];
        _creations = PartitionedRateLimiter.Create<string, string>(source =>
            RateLimitPartition.GetFixedWindowLimiter(source, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = _options.CreationsPerHourPerIp,
                Window = TimeSpan.FromHours(1),
            }));
    }

    public bool Enabled => _options.Enabled;

    public AnonymousTunnelOptions Options => _options;

    /// <summary>
    /// The key anonymous limits are counted by: the IPv4 address, or the /64 network of an IPv6 address.
    /// <paramref name="remoteIp"/> must already reflect the trusted-proxy configuration (forwarded headers).
    /// </summary>
    public static string SourceKey(IPAddress? remoteIp)
    {
        if (remoteIp is null)
        {
            return "unknown";
        }

        if (remoteIp.IsIPv4MappedToIPv6)
        {
            remoteIp = remoteIp.MapToIPv4();
        }

        if (remoteIp.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(remoteIp))
        {
            var bytes = remoteIp.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return $"{new IPAddress(bytes)}/64";
        }

        return remoteIp.ToString();
    }

    public bool IsBlocked(IPAddress? remoteIp, string source)
    {
        if (_blockedSources.ContainsKey(source))
        {
            return true;
        }

        if (remoteIp is null)
        {
            return false;
        }

        var address = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
        return _blockedNetworks.Any(network => network.Contains(address));
    }

    /// <summary>Blocks a source until the gateway restarts (operator action against abuse).</summary>
    public void Block(string source) => _blockedSources[source] = 0;

    /// <summary>Counts one registration attempt against the source's hourly allowance.</summary>
    public bool TryAcquireCreation(string source)
    {
        using var lease = _creations.AttemptAcquire(source);
        return lease.IsAcquired;
    }

    public bool IsQuarantined(string subdomain) =>
        _quarantine.TryGetValue(subdomain, out var until) && until > _clock.GetUtcNow();

    /// <summary>Called when an anonymous tunnel ends: its name stays unavailable to explicit claims for a while.</summary>
    public void Released(string subdomain)
    {
        var now = _clock.GetUtcNow();
        if (_quarantine.Count >= MaxQuarantinedSubdomains)
        {
            foreach (var (name, until) in _quarantine)
            {
                if (until <= now)
                {
                    _quarantine.TryRemove(name, out _);
                }
            }
        }

        // Bounded memory: past the cap (only reachable with very generous limits), new names are not quarantined.
        if (_quarantine.Count < MaxQuarantinedSubdomains)
        {
            _quarantine[subdomain] = now + _options.SubdomainQuarantine;
        }
    }

    public void Dispose() => _creations.Dispose();
}
