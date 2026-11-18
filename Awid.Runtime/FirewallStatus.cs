using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Awid.Runtime;

/// <summary>
/// The record written by <c>deploy-vm/awid-firewall-verify.sh</c> (root-owned oneshot, run at boot and by a timer) to
/// <c>/run/awid-firewall/status.json</c>. The Runtime Manager never inspects the kernel itself: it only reads this file.
/// </summary>
public sealed record FirewallStatus
{
    public const int CurrentSchema = 1;

    [JsonPropertyName("schema")] public int Schema { get; init; }

    /// <summary>False while a verification is running (the script invalidates the previous record first), after any failed check, and after a crash mid-run.</summary>
    [JsonPropertyName("ok")] public bool Ok { get; init; }

    /// <summary>UTC time the verdict was written.</summary>
    [JsonPropertyName("generatedAt")] public DateTimeOffset GeneratedAt { get; init; }

    /// <summary>Kernel boot ID at write time; a record from an earlier boot says nothing about this one.</summary>
    [JsonPropertyName("bootId")] public string BootId { get; init; } = "";

    /// <summary>SHA-256 of /etc/awid/firewall/docker-user.v4.rules and .v6.rules as read by the verifier.</summary>
    [JsonPropertyName("v4FileSha256")] public string V4FileSha256 { get; init; } = "";
    [JsonPropertyName("v6FileSha256")] public string V6FileSha256 { get; init; } = "";

    /// <summary>SHA-256 of the live DOCKER-USER chain, normalised the way iptables-save prints it. Equal to the reviewed file's normalised chain when ok.</summary>
    [JsonPropertyName("v4ChainSha256")] public string V4ChainSha256 { get; init; } = "";
    [JsonPropertyName("v6ChainSha256")] public string V6ChainSha256 { get; init; } = "";

    /// <summary>The two host-input rules (tenant bridges may not talk to the host) are the first rules of ufw's input chain, IPv4 and IPv6.</summary>
    [JsonPropertyName("hostInput")] public bool HostInput { get; init; }

    /// <summary>"loaded", "available" or "missing". The physdev rule needs the kernel module.</summary>
    [JsonPropertyName("xtPhysdev")] public string XtPhysdev { get; init; } = "";

    /// <summary>Informational: "loaded" or "not-loaded".</summary>
    [JsonPropertyName("brNetfilter")] public string BrNetfilter { get; init; } = "";

    [JsonPropertyName("failures")] public List<string> Failures { get; init; } = [];
}

public sealed record FirewallStatusResult(bool Ok, string Reason);

/// <summary>What the Runtime Manager requires a status to be bound to.</summary>
public sealed record FirewallExpectations(string V4FileSha256, string V6FileSha256, TimeSpan MaxAge)
{
    /// <summary>Tolerated clock difference for a status stamped in the future.</summary>
    public static readonly TimeSpan FutureSkew = TimeSpan.FromSeconds(30);
}

/// <summary>Pure evaluation of a status record. Every doubt is a failure: the Runtime Manager fails closed.</summary>
public static partial class FirewallStatusEvaluator
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex(@"^[0-9a-f]{64}\z")]
    private static partial Regex Sha256Pattern();

    public static FirewallStatusResult Evaluate(string? json, DateTimeOffset now, string? currentBootId, FirewallExpectations expected)
    {
        if (!Sha256Pattern().IsMatch(expected.V4FileSha256 ?? "") || !Sha256Pattern().IsMatch(expected.V6FileSha256 ?? ""))
            return Fail("expected rule-file hashes are not configured (Runtime:FirewallExpectedV4Sha256 / V6Sha256)");

        if (string.IsNullOrWhiteSpace(json)) return Fail("status file is missing or empty");

        FirewallStatus? status;
        try { status = JsonSerializer.Deserialize<FirewallStatus>(json, Json); }
        catch (JsonException) { return Fail("status file is not valid JSON"); }
        if (status is null) return Fail("status file is not valid JSON");

        if (status.Schema != FirewallStatus.CurrentSchema) return Fail($"unsupported status schema {status.Schema}");

        // A failed or in-progress record is a failure no matter what else it says.
        if (!status.Ok)
            return Fail(status.Failures is { Count: > 0 } ? "verifier reported: " + string.Join("; ", status.Failures) : "verifier has not reported success (verification failed, is running, or was interrupted)");

        if (status.GeneratedAt == default) return Fail("status has no timestamp");
        if (status.GeneratedAt > now + FirewallExpectations.FutureSkew) return Fail("status is stamped in the future");
        if (now - status.GeneratedAt > expected.MaxAge) return Fail($"status is stale (older than {expected.MaxAge.TotalSeconds:0} seconds)");

        if (string.IsNullOrWhiteSpace(currentBootId)) return Fail("current boot ID is unavailable");
        if (!string.Equals((status.BootId ?? "").Trim(), currentBootId.Trim(), StringComparison.OrdinalIgnoreCase))
            return Fail("status was written during a different boot");

        if (!string.Equals(status.V4FileSha256, expected.V4FileSha256, StringComparison.OrdinalIgnoreCase))
            return Fail("IPv4 rule file hash differs from the expected hash");
        if (!string.Equals(status.V6FileSha256, expected.V6FileSha256, StringComparison.OrdinalIgnoreCase))
            return Fail("IPv6 rule file hash differs from the expected hash");

        if (!Sha256Pattern().IsMatch(status.V4ChainSha256 ?? "") || !Sha256Pattern().IsMatch(status.V6ChainSha256 ?? ""))
            return Fail("status carries no live-chain hashes");

        if (!status.HostInput) return Fail("host-input rules are not in place");
        if (!string.Equals(status.XtPhysdev, "loaded", StringComparison.Ordinal) && !string.Equals(status.XtPhysdev, "available", StringComparison.Ordinal))
            return Fail("xt_physdev is not available");

        return new FirewallStatusResult(true, "firewall verified");

        static FirewallStatusResult Fail(string reason) => new(false, reason);
    }
}
