using System.Text.Json;

namespace Awid.Cli.Deploy;

public enum DockerEndpointKind
{
    /// <summary>The user set <c>DOCKER_HOST</c> (or docker could not be asked): leave the endpoint to the environment, exactly as the user's own docker would see it.</summary>
    Inherit,

    /// <summary>The current context names a daemon address that needs nothing from the user's docker configuration: pin it, so a temporary configuration directory still reaches the same daemon.</summary>
    Pinned,

    /// <summary>The current context is a TLS endpoint whose certificates live in the user's docker configuration. A temporary configuration directory would lose them.</summary>
    NeedsUserConfig,
}

public sealed record DockerEndpoint(DockerEndpointKind Kind, string? Host = null);

/// <summary>
/// Works out which Docker daemon the user's docker would talk to, so the push can run with a temporary <c>DOCKER_CONFIG</c> (holding only the short-lived registry
/// credential) and still reach that same daemon. The user's own configuration is never read from, written to or modified by the push, except in the TLS fallback.
/// </summary>
public sealed class DockerEndpointResolver(IDockerRunner docker, Func<string, string?> environment)
{
    public async Task<DockerEndpoint> ResolveAsync(CancellationToken cancellationToken)
    {
        // An explicit DOCKER_HOST wins over any context in docker itself; keep that.
        if (!string.IsNullOrWhiteSpace(environment("DOCKER_HOST"))) return new DockerEndpoint(DockerEndpointKind.Inherit);

        var inspect = await docker.RunAsync(["context", "inspect"], DockerEnvironment.Inherit, null, null, null, cancellationToken);
        if (inspect.ExitCode != 0) return new DockerEndpoint(DockerEndpointKind.Inherit);   // docker itself will explain, at the first real command

        try
        {
            using var document = JsonDocument.Parse(inspect.Stdout);
            var context = document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0 ? document.RootElement[0] : document.RootElement;
            if (context.ValueKind != JsonValueKind.Object
                || !context.TryGetProperty("Endpoints", out var endpoints) || !endpoints.TryGetProperty("docker", out var dockerEndpoint)
                || !dockerEndpoint.TryGetProperty("Host", out var hostElement) || hostElement.GetString() is not { Length: > 0 } host)
                return new DockerEndpoint(DockerEndpointKind.Inherit);

            var hasTlsMaterial = context.TryGetProperty("TLSMaterial", out var tls) && tls.ValueKind == JsonValueKind.Object
                && tls.TryGetProperty("docker", out var files) && files.ValueKind == JsonValueKind.Array && files.GetArrayLength() > 0;
            if (hasTlsMaterial) return new DockerEndpoint(DockerEndpointKind.NeedsUserConfig, host);

            var scheme = host.Split("://", 2)[0].ToLowerInvariant();
            return scheme is "unix" or "npipe" or "ssh" or "tcp" ? new DockerEndpoint(DockerEndpointKind.Pinned, host) : new DockerEndpoint(DockerEndpointKind.Inherit);
        }
        catch (JsonException)
        {
            return new DockerEndpoint(DockerEndpointKind.Inherit);
        }
    }
}
