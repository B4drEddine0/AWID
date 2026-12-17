using System.Text.RegularExpressions;

namespace Awid.Runtime;

/// <summary>
/// Validates the fields of a <see cref="StartRequest"/> that reach Docker object names, kernel interface names, Caddy
/// hostnames, upstream addresses, resource limits or the image pull. The Runtime Manager does not trust the Deploy API to have
/// validated them; the Deploy API runs the same field checks (<see cref="ValidateFields"/>) so a bad request is a 400 before any record exists.
/// </summary>
public static partial class RequestValidator
{
    private const int MaxEnvVars = 128;
    private const int MaxHealthPathLength = 256;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z")]
    private static partial Regex EnvKeyPattern();

    /// <summary>All problems with the request against the default limits and a placeholder registry; empty when it is acceptable.</summary>
    public static IReadOnlyList<string> Validate(StartRequest request) => Validate(request, new RuntimeOptions { AcrHostname = "registry.example.com" });

    /// <summary>
    /// All problems with the request; empty when it is acceptable. Resource limits must be finite and at least the configured
    /// minimum; a value above the configured maximum is accepted here and CLAMPED by <see cref="ContainerManager"/> (the
    /// documented contract). Zero, negative, NaN and infinite values never reach Docker, which would read them as "unlimited".
    /// </summary>
    public static IReadOnlyList<string> Validate(StartRequest request, RuntimeOptions limits)
    {
        var problems = new List<string>();
        if (!TenantNaming.IsValidDeploymentId(request.DeploymentId))
            problems.Add("Deployment ID must be exactly 32 lower-case hexadecimal characters.");
        problems.AddRange(ValidateFields(request.DeploymentName, request.Port, request.ImageRef, request.OwnerId, request.MemoryMb, request.CpuCores,
            request.DiskMb, request.PidsLimit, request.HealthCheckPath, request.EnvVars, limits));
        if (request.Subdomains is { } subdomains)
        {
            if (subdomains.Count is 0 or > CaddyClient.MaxSubdomains) problems.Add($"A deployment has 1 to {CaddyClient.MaxSubdomains} subdomains.");
            problems.AddRange(subdomains.Select(TenantNaming.DeploymentNameProblem).OfType<string>());
        }
        return problems;
    }

    /// <summary>The checks that do not depend on the deployment ID. Shared with the Deploy API.</summary>
    public static IReadOnlyList<string> ValidateFields(string? name, int port, string? imageRef, string? ownerId, int memoryMb, double cpuCores, int diskMb,
        int pidsLimit, string? healthCheckPath, IReadOnlyDictionary<string, string>? envVars, RuntimeOptions limits)
    {
        var problems = new List<string>();

        if (limits.LimitsProblem() is { } misconfigured) problems.Add(misconfigured);
        if (memoryMb < limits.MinMemoryMb)
            problems.Add($"Memory must be at least {limits.MinMemoryMb} MB (got {memoryMb}).");
        if (!double.IsFinite(cpuCores) || cpuCores < limits.MinCpuCores)
            problems.Add($"CPU must be a finite number of at least {limits.MinCpuCores} cores (got {cpuCores}).");
        if (diskMb < limits.MinDiskMb)
            problems.Add($"Disk must be at least {limits.MinDiskMb} MB (got {diskMb}).");
        if (pidsLimit < limits.MinPids)
            problems.Add($"PID limit must be at least {limits.MinPids} (got {pidsLimit}).");

        if (TenantNaming.DeploymentNameProblem(name) is { } nameProblem)
            problems.Add(nameProblem);

        if (port is < 1 or > 65535)
            problems.Add("Port must be between 1 and 65535.");

        // The image policy: the configured ACR only, a digest, and the owner's own namespace (see ImageReference).
        var (_, imageProblems) = ImageReference.Parse(imageRef, limits.AcrHostname, ownerId);
        problems.AddRange(imageProblems);

        var path = healthCheckPath;
        if (string.IsNullOrEmpty(path) || path[0] != '/' || path.Length > MaxHealthPathLength || path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            problems.Add("Health check path must start with '/' and contain no whitespace or control characters.");

        envVars ??= new Dictionary<string, string>();
        if (envVars.Count > MaxEnvVars)
            problems.Add($"At most {MaxEnvVars} environment variables are allowed.");
        foreach (var key in envVars.Keys.Where(k => !EnvKeyPattern().IsMatch(k)))
            problems.Add($"Environment variable name '{key}' is not valid.");

        return problems;
    }
}
