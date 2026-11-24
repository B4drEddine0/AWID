using System.Net;
using System.Text.RegularExpressions;

namespace Awid.Runtime;

/// <summary>
/// The image policy, in one place, shared by the Deploy API (early 400) and the Runtime Manager (authoritative).
///
/// The ONLY accepted form is <c>&lt;AcrHostname&gt;/&lt;OwnerId&gt;/&lt;repository path&gt;@sha256:&lt;64 lower-case hex&gt;</c>:
///  - the registry is the configured Azure Container Registry host, nothing else (no docker.io shorthand, no other host, no IP address,
///    no loopback registry, which Docker would treat as an insecure registry);
///  - an immutable digest is required: no tag, no tag together with a digest, no name-only reference (the Engine API pulls every tag
///    of a name-only reference), no bare image ID (<c>sha256:…</c>), which would name an image that is already on the host;
///  - the repository sits under the deploying user's own namespace (<c>{OwnerId}/…</c>, the authenticated server-side user ID), so one
///    user cannot run another user's image from the same registry.
/// </summary>
public sealed partial record ImageReference(string Host, string Repository, string Digest)
{
    /// <summary>The canonical reference handed to Docker: <c>host/repository@sha256:…</c>.</summary>
    public string Canonical => $"{Host}/{Repository}@{Digest}";

    /// <summary>The repository as the registry names it (without the host).</summary>
    public override string ToString() => Canonical;

    private const int MaxRepositoryLength = 255;

    // docker/distribution reference grammar for a path component: lower-case alphanumerics with single separators ('.', '_', '__', '-'+).
    [GeneratedRegex(@"^[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*\z")]
    private static partial Regex ComponentPattern();

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z")]
    private static partial Regex DigestPattern();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*(?::[0-9]{1,5})?\z")]
    private static partial Regex HostPattern();

    /// <summary>Why a configured registry hostname is unusable as the ACR host (null when fine). Loopback names and IP addresses are never accepted.</summary>
    public static string? HostnameProblem(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "The registry hostname (AcrHostname) is not configured.";
        if (!HostPattern().IsMatch(host)) return $"The registry hostname '{host}' is not a lower-case DNS name (optionally with a port).";
        var nameOnly = host.Contains(':') ? host[..host.IndexOf(':')] : host;
        if (IPAddress.TryParse(nameOnly, out _)) return "The registry hostname must be a DNS name, not an IP address.";
        if (nameOnly.Equals("localhost", StringComparison.Ordinal) || nameOnly.EndsWith(".localhost", StringComparison.Ordinal))
            return "The registry hostname must not be a loopback name (Docker treats loopback registries as insecure).";
        if (!nameOnly.Contains('.')) return "The registry hostname must be a fully qualified name such as myregistry.azurecr.io.";
        return null;
    }

    /// <summary>Parses and checks a reference against the policy; the problems are empty when <paramref name="reference"/> is set.</summary>
    public static (ImageReference? Reference, IReadOnlyList<string> Problems) Parse(string? imageRef, string? acrHostname, string? ownerId)
    {
        var problems = new List<string>();

        if (HostnameProblem(acrHostname) is { } hostProblem) { problems.Add(hostProblem); return (null, problems); }
        var configuredHost = acrHostname!.ToLowerInvariant();

        if (string.IsNullOrEmpty(imageRef) || imageRef.Length > 512 || imageRef.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            problems.Add("Image reference is required, at most 512 characters and must not contain whitespace.");
            return (null, problems);
        }

        var at = imageRef.IndexOf('@');
        if (at < 0 || imageRef.IndexOf('@', at + 1) >= 0)
        {
            problems.Add($"Image reference must be pinned by digest: {configuredHost}/<user-id>/<repository>@sha256:<64 hex digits> (a tag or a name alone is not accepted).");
            return (null, problems);
        }

        var name = imageRef[..at];
        var digest = imageRef[(at + 1)..];
        if (!DigestPattern().IsMatch(digest)) problems.Add("Image digest must be sha256: followed by 64 lower-case hexadecimal digits.");

        var slash = name.IndexOf('/');
        if (slash <= 0)
        {
            problems.Add($"Image reference must start with the registry host {configuredHost}/.");
            return (null, problems);
        }
        var host = name[..slash];
        var repository = name[(slash + 1)..];

        if (!string.Equals(host, configuredHost, StringComparison.OrdinalIgnoreCase))
            problems.Add($"Images may only come from the registry {configuredHost} (got '{host}').");

        var components = repository.Split('/');
        if (repository.Length == 0 || repository.Length > MaxRepositoryLength || components.Any(c => !ComponentPattern().IsMatch(c)))
            problems.Add("Image repository must consist of lower-case path components (a-z, 0-9 and single '.', '_' or '-' separators). A tag is not allowed.");
        else
        {
            if (components.Length < 2) problems.Add("Image repository must be <user-id>/<name>: it must sit under your own namespace.");
            if (string.IsNullOrEmpty(ownerId) || !string.Equals(components[0], ownerId, StringComparison.Ordinal))
                problems.Add("Image repository must sit under your own user ID namespace; another user's namespace is not allowed.");
        }

        return problems.Count > 0 ? (null, problems) : (new ImageReference(configuredHost, repository, digest), problems);
    }
}
