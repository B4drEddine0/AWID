using Awid.Deploy.Data;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// The result of one DNS check. <see cref="Conclusive"/> false: the lookup itself failed, so neither success nor failure may be acted upon (the monitor never
/// deactivates a name because a resolver was down). <see cref="Problem"/>: what is wrong and what to do, for the user.
/// </summary>
public sealed record DnsCheck(bool Ok, bool Conclusive, string? Problem)
{
    public static readonly DnsCheck Passed = new(true, true, null);
    public static DnsCheck Fails(string problem) => new(false, true, problem);
    public static DnsCheck Unknown(string why) => new(false, false, $"DNS could not be checked right now ({why}). Nothing was changed; try again in a few minutes.");
}

/// <summary>One DNS record a user must create, as the dashboard and the CLI show it.</summary>
public sealed record DnsInstruction(string Purpose, string Type, string Name, string Value, string? Note = null);

/// <summary>The server-side DNS checks of a custom domain. Nothing a browser or the CLI reports about DNS is ever trusted; only these decide.</summary>
public sealed class DomainChecks(IDnsLookup dns, IOptions<DeployOptions> options)
{
    private CustomDomainOptions O => options.Value.CustomDomains;

    /// <summary>The TXT record proves the user controls the name's DNS: <c>_awid-challenge.&lt;name&gt;</c> must hold THIS claim's value.</summary>
    public async Task<DnsCheck> OwnershipAsync(CustomDomain domain, CancellationToken ct)
    {
        var name = CustomDomainRules.TxtName(domain.Hostname);
        var answer = await dns.QueryAsync(name, "TXT", ct);
        if (!answer.Ok) return DnsCheck.Unknown(answer.Error ?? "lookup failed");
        var expected = CustomDomainRules.TxtValue(domain.VerificationToken);
        var values = answer.Records.Where(r => r.Type == "TXT" && r.Name == name).Select(r => r.Data.Trim()).ToList();
        if (values.Contains(expected, StringComparer.Ordinal)) return DnsCheck.Passed;
        if (values.Any(v => v.StartsWith("awid-domain-verification=", StringComparison.Ordinal)))
            return DnsCheck.Fails($"The TXT record {name} holds a different verification value (perhaps from an earlier claim). Replace it with the value shown for this domain.");
        return DnsCheck.Fails($"No TXT record {name} with the verification value was found yet. Add it at your DNS provider; changes can take from a few minutes to a few hours to be visible.");
    }

    /// <summary>
    /// Whether the name is a zone apex (has its own SOA record, e.g. example.com or example.co.uk), which cannot have a CNAME; null when DNS could not tell.
    /// </summary>
    public async Task<bool?> IsApexAsync(string hostname, CancellationToken ct)
    {
        var answer = await dns.QueryAsync(hostname, "SOA", ct);
        if (!answer.Ok) return null;
        return answer.Records.Any(r => r.Type == "SOA" && r.Name == hostname);
    }

    /// <summary>
    /// The name must resolve (directly, or through a CNAME chain) to the Deploy VM's addresses and NOTHING else, in both IPv4 and IPv6, and no CAA record may forbid
    /// Let's Encrypt from issuing its certificate. Only then is it put on a route (and Caddy asks for a certificate).
    /// </summary>
    public async Task<DnsCheck> RoutingAsync(string hostname, string deploymentName, CancellationToken ct)
    {
        var target = $"{deploymentName}.{options.Value.PublicDomain}";
        var a = await dns.QueryAsync(hostname, "A", ct);
        if (!a.Ok) return DnsCheck.Unknown(a.Error ?? "lookup failed");
        var v4 = a.Records.Where(r => r.Type == "A").Select(r => r.Data).Distinct().ToList();
        if (!a.Exists || v4.Count == 0)
            return DnsCheck.Fails($"{hostname} does not resolve to an address yet. Create the routing record shown (a CNAME to {target}, or for an apex domain the A record).");
        var foreign = v4.Where(ip => !O.ExpectedIPv4.Contains(ip)).ToList();
        if (foreign.Count > 0)
        {
            var via = a.Records.FirstOrDefault(r => r.Type == "CNAME")?.Data;
            return DnsCheck.Fails($"{hostname} resolves to {string.Join(", ", foreign)}{(via is null ? "" : $" (through {via})")}, which is not AWID. Point it only to AWID as shown, "
                + "and remove other A records. If your DNS provider proxies the name (for example Cloudflare's orange cloud), switch the proxy off for it.");
        }

        var aaaa = await dns.QueryAsync(hostname, "AAAA", ct);
        if (!aaaa.Ok) return DnsCheck.Unknown(aaaa.Error ?? "lookup failed");
        var v6 = aaaa.Records.Where(r => r.Type == "AAAA").Select(r => r.Data).Distinct().ToList();
        var foreign6 = v6.Where(ip => !O.ExpectedIPv6.Contains(ip, StringComparer.OrdinalIgnoreCase)).ToList();
        if (foreign6.Count > 0)
            return DnsCheck.Fails(O.ExpectedIPv6.Count == 0
                ? $"{hostname} has an AAAA (IPv6) record to {string.Join(", ", foreign6)}. AWID Deploy is reached over IPv4: remove the AAAA record, or IPv6 visitors go elsewhere."
                : $"{hostname} has an AAAA (IPv6) record to {string.Join(", ", foreign6)}, which is not AWID. Remove it or point it to AWID as shown.");

        return await CaaAsync(hostname, ct);
    }

    /// <summary>
    /// CAA (RFC 8659): the closest name (the name itself, then its parents) that HAS CAA records decides which certificate authorities may issue. When such records
    /// exist and none allows Let's Encrypt (Caddy's issuer), the certificate would be refused. A CAA lookup that fails is not held against the user.
    /// </summary>
    private async Task<DnsCheck> CaaAsync(string hostname, CancellationToken ct)
    {
        var labels = hostname.Split('.');
        for (var i = 0; i < labels.Length - 1; i++)
        {
            var name = string.Join('.', labels[i..]);
            var caa = await dns.QueryAsync(name, "CAA", ct);
            if (!caa.Ok) return DnsCheck.Passed;
            var records = caa.Records.Where(r => r.Type == "CAA" && r.Name == name).Select(r => r.Data).ToList();
            if (records.Count == 0) continue;
            // Data: '0 issue "letsencrypt.org"'
            var issuers = records.Select(r => r.Split(' ', 3)).Where(p => p.Length == 3 && p[1] is "issue" or "issuewild")
                .Select(p => p[2].Trim('"').Split(';')[0].Trim().ToLowerInvariant()).ToList();
            if (records.Any(r => r.Split(' ', 3) is { Length: 3 } p && p[1] == "issue") && !issuers.Contains("letsencrypt.org"))
                return DnsCheck.Fails($"A CAA record on {name} does not allow Let's Encrypt to issue certificates for {hostname}. Add the record CAA 0 issue \"letsencrypt.org\" on {name}.");
            return DnsCheck.Passed;
        }
        return DnsCheck.Passed;
    }

    /// <summary>The records to create, in order: the ownership TXT record, then the routing record(s).</summary>
    public IReadOnlyList<DnsInstruction> Instructions(CustomDomain domain, string deploymentName, bool? apex)
    {
        var list = new List<DnsInstruction>
        {
            new("ownership", "TXT", CustomDomainRules.TxtName(domain.Hostname), CustomDomainRules.TxtValue(domain.VerificationToken),
                "Proves the domain is yours. Keep it: ownership is checked again regularly."),
        };
        if (apex == true)
        {
            foreach (var ip in O.ExpectedIPv4) list.Add(new("routing", "A", domain.Hostname, ip, "An apex domain cannot have a CNAME record. Remove any other A records."));
            foreach (var ip in O.ExpectedIPv6) list.Add(new("routing", "AAAA", domain.Hostname, ip));
            if (O.ExpectedIPv6.Count == 0) list[^1] = list[^1] with { Note = "An apex domain cannot have a CNAME record. Remove any other A and all AAAA records." };
        }
        else
        {
            list.Add(new("routing", "CNAME", domain.Hostname, $"{deploymentName}.{options.Value.PublicDomain}",
                apex is null ? "If this is your domain's apex (for example example.com), use the A record shown in the documentation instead." : null));
        }
        return list;
    }
}
