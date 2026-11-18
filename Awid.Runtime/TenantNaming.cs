using System.Text.RegularExpressions;

namespace Awid.Runtime;

/// <summary>
/// The naming contract between the Runtime Manager and the host firewall (deploy-vm/firewall/docker-user.*.rules).
/// The firewall matches tenant bridges by KERNEL interface name (<c>-i deploy-+</c>), not by Docker network name, so every
/// tenant network must be created with <c>com.docker.network.bridge.name=deploy-&lt;8 hex&gt;</c>. Docker would otherwise
/// name the bridge <c>br-&lt;id&gt;</c> and none of the tenant rules (nor rule 7's <c>! -o deploy-+</c> exception) would match.
/// </summary>
public static partial class TenantNaming
{
    /// <summary>Kernel interface-name prefix of every tenant bridge; the firewall matches <c>deploy-+</c>.</summary>
    public const string BridgePrefix = "deploy-";

    /// <summary>Hex characters of the deployment ID that follow the prefix in the bridge name.</summary>
    public const int BridgeIdLength = 8;

    /// <summary>Linux IFNAMSIZ is 16 including the terminating NUL.</summary>
    public const int MaxInterfaceNameLength = 15;

    public const string BridgeNameOption = "com.docker.network.bridge.name";
    public const string IccOption = "com.docker.network.bridge.enable_icc";
    public const string MasqueradeOption = "com.docker.network.bridge.enable_ip_masquerade";

    public const string ManagedLabel = "awid.managed";
    public const string DeploymentIdLabel = "awid.deployment-id";

    [GeneratedRegex(@"^[0-9a-f]{32}\z")]
    private static partial Regex DeploymentIdPattern();

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex DeploymentNamePattern();

    /// <summary>
    /// Subdomains a tenant may never claim: they name AWID's own endpoints (the Deploy API on <c>deploy.&lt;domain&gt;</c>,
    /// the Caddy health probe, infrastructure services) or would be mistaken for them. Compared after lower-casing.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "deploy", "www", "api", "admin", "administrator", "root", "caddy", "postgres", "postgresql", "registry",
        "mail", "smtp", "imap", "pop", "ftp", "ns", "ns1", "ns2", "status", "metrics", "health", "healthz", "ready",
        "docs", "dashboard", "console", "login", "auth", "static", "assets", "cdn", "awid", "tunnel", "gateway",
        "localhost", "internal", "private", "runtime", "docker",
    };

    /// <summary>The Docker network and container name for a deployment (<c>deploy-{id}</c>). Does not validate.</summary>
    public static string NetworkName(string deploymentId) => $"{BridgePrefix}{deploymentId}";

    /// <summary>The kernel bridge name: <c>deploy-</c> plus the first 8 hex characters (15 characters in all).</summary>
    public static string BridgeName(string deploymentId)
    {
        RequireDeploymentId(deploymentId);
        return BridgePrefix + deploymentId[..BridgeIdLength];
    }

    public static bool IsValidDeploymentId(string? id) => id is not null && DeploymentIdPattern().IsMatch(id);

    /// <summary>Throws <see cref="ArgumentException"/> unless the ID is exactly 32 lower-case hex characters.</summary>
    public static string RequireDeploymentId(string? id)
    {
        if (!IsValidDeploymentId(id))
            throw new ArgumentException("Deployment ID must be exactly 32 lower-case hexadecimal characters.", nameof(id));
        return id!;
    }

    /// <summary>Why a deployment name is unacceptable as a public subdomain, or null when it is fine.</summary>
    public static string? DeploymentNameProblem(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "Deployment name is required.";
        if (!DeploymentNamePattern().IsMatch(name))
            return "Deployment name must be 1-63 characters of a-z, 0-9 and '-', starting and ending with a letter or digit.";
        if (name.Length >= 4 && name[2] == '-' && name[3] == '-')
            return "Deployment name must not have '--' in the third and fourth position (reserved for internationalised names).";
        if (ReservedNames.Contains(name)) return $"Deployment name '{name}' is reserved.";
        return null;
    }
}
