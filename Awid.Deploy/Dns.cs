using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>One DNS record of an answer: its owner name, type and data (TXT data without the surrounding quotes, names without the trailing dot).</summary>
public sealed record DnsRecord(string Name, string Type, string Data);

/// <summary>
/// The answer to one question. <see cref="Ok"/> false means the lookup itself failed (a resolver error or timeout): nothing may be concluded from it, neither
/// presence nor absence. <see cref="Exists"/> false (NXDOMAIN) means the name does not exist at all.
/// </summary>
public sealed record DnsAnswer(bool Ok, bool Exists, IReadOnlyList<DnsRecord> Records, string? Error = null)
{
    public static DnsAnswer Failed(string error) => new(false, false, [], error);
}

/// <summary>Public DNS, as the internet sees it. Server-side only: a result a browser reports is never trusted.</summary>
public interface IDnsLookup
{
    Task<DnsAnswer> QueryAsync(string name, string type, CancellationToken ct);
}

/// <summary>
/// DNS over HTTPS (the JSON API of public resolvers, by default Cloudflare's and Google's): no DNS library, no dependency on the VM's resolver configuration or its
/// cache, and the same view a visitor's resolver has. The first endpoint is asked; another one only when it fails.
/// </summary>
public sealed class DohDnsLookup(IHttpClientFactory httpClientFactory, IOptions<DeployOptions> options, ILogger<DohDnsLookup> logger) : IDnsLookup
{
    public const string ClientName = "dns-over-https";

    private static readonly Dictionary<int, string> TypeNames = new() { [1] = "A", [5] = "CNAME", [6] = "SOA", [16] = "TXT", [28] = "AAAA", [257] = "CAA" };

    public async Task<DnsAnswer> QueryAsync(string name, string type, CancellationToken ct)
    {
        string? lastError = null;
        foreach (var endpoint in options.Value.CustomDomains.DnsOverHttpsEndpoints)
        {
            try
            {
                var client = httpClientFactory.CreateClient(ClientName);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}?name={Uri.EscapeDataString(name)}&type={Uri.EscapeDataString(type)}");
                request.Headers.Accept.ParseAdd("application/dns-json");
                using var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode) { lastError = $"{new Uri(endpoint).Host} answered {(int)response.StatusCode}"; continue; }
                var body = await response.Content.ReadFromJsonAsync<DohResponse>(ct);
                if (body is null) { lastError = "empty answer"; continue; }
                switch (body.Status)
                {
                    case 0:   // NOERROR
                    case 3:   // NXDOMAIN
                        var records = (body.Answer ?? []).Select(a => new DnsRecord(
                            a.Name.TrimEnd('.').ToLowerInvariant(),
                            TypeNames.TryGetValue(a.Type, out var t) ? t : a.Type.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            a.Type == 16 ? Unquote(a.Data) : a.Data.TrimEnd('.').ToLowerInvariant())).ToList();
                        return new DnsAnswer(true, body.Status == 0, records);
                    default:
                        lastError = $"resolver status {body.Status} (SERVFAIL or REFUSED: the domain's name servers did not answer correctly)";
                        continue;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                lastError = $"{ex.GetType().Name}";
                logger.LogDebug(ex, "DNS over HTTPS query {Name} {Type} via {Endpoint} failed", name, type, endpoint);
            }
        }
        return DnsAnswer.Failed(lastError ?? "no DNS-over-HTTPS endpoint is configured");
    }

    /// <summary>A TXT record's character strings joined (the JSON API returns them quoted, possibly split into several 255-byte strings).</summary>
    internal static string Unquote(string data)
    {
        var parts = System.Text.RegularExpressions.Regex.Matches(data, "\"((?:[^\"\\\\]|\\\\.)*)\"");
        return parts.Count == 0 ? data : string.Concat(parts.Select(m => m.Groups[1].Value.Replace("\\\"", "\"")));
    }

    private sealed record DohResponse([property: JsonPropertyName("Status")] int Status, [property: JsonPropertyName("Answer")] List<DohRecord>? Answer);
    private sealed record DohRecord([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("type")] int Type, [property: JsonPropertyName("data")] string Data);
}

/// <summary>Custom domains (<c>Deploy:CustomDomains</c>). OFF until the operator configures the Deploy VM's public addresses and turns it on.</summary>
public sealed class CustomDomainOptions
{
    /// <summary>Master switch. Off: the endpoints answer that custom domains are not available, and nothing is checked or routed.</summary>
    public bool Enabled { get; set; }

    /// <summary>The Deploy VM's public IPv4 addresses (what <c>&lt;name&gt;.awid.tech</c> resolves to). A custom name may be routed only when it resolves to these and nothing else.</summary>
    public List<string> ExpectedIPv4 { get; set; } = [];

    /// <summary>The Deploy VM's public IPv6 addresses, when it has any. Empty: a custom name must have NO AAAA record (it would send IPv6 visitors elsewhere).</summary>
    public List<string> ExpectedIPv6 { get; set; } = [];

    /// <summary>DNS-over-HTTPS JSON endpoints, asked in order.</summary>
    public List<string> DnsOverHttpsEndpoints { get; set; } = ["https://cloudflare-dns.com/dns-query", "https://dns.google/resolve"];

    /// <summary>Domains of AWID itself (besides <see cref="DeployOptions.PublicDomain"/>): no name under them can be claimed.</summary>
    public List<string> ReservedSuffixes { get; set; } = ["awid.dev"];

    /// <summary>How often the monitor runs.</summary>
    public TimeSpan MonitorInterval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How often a claim that is not active yet is checked again on its own (the user can always check at once).</summary>
    public TimeSpan PendingRecheckInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How often a verified name's ownership (TXT) and routing are re-checked (while its TXT record is missing: every <see cref="PendingRecheckInterval"/>).</summary>
    public TimeSpan ActiveRecheckInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long an active name may keep failing its ROUTING check (it no longer points only to AWID) before it is taken off the route.</summary>
    public TimeSpan LostGrace { get; set; } = TimeSpan.FromDays(3);

    /// <summary>
    /// How long after its ownership TXT record was FIRST found missing (conclusively) a name is taken off the route: the old tenant stops receiving its traffic. The
    /// claim stays reserved (nobody else can take the name) until <see cref="OwnershipReleaseAfter"/>, and the name is served again if the record comes back.
    /// </summary>
    public TimeSpan OwnershipUnrouteAfter { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long after its ownership TXT record was first found missing a claim is released, so the name's new owner can claim it.</summary>
    public TimeSpan OwnershipReleaseAfter { get; set; } = TimeSpan.FromDays(3);

    /// <summary>How long a claim may stay unverified before it is removed (it frees the allowance).</summary>
    public TimeSpan PendingExpiry { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often a certificate that is not ready is checked; a ready one is checked every <see cref="ActiveRecheckInterval"/>.</summary>
    public TimeSpan CertificateRecheckInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether everything needed to offer custom domains is configured.</summary>
    public bool Available => Enabled && ExpectedIPv4.Count > 0;
}
