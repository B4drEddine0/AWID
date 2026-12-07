using System.Text.Json;
using System.Text.RegularExpressions;

namespace Awid.Cli.Deploy;

/// <summary>
/// The credential half of <c>awid deploy push</c>: get a short-lived registry credential, push with it from an isolated Docker configuration, read the digest back, and
/// revoke the credential - on every path, including failure and Ctrl+C. The user's Docker configuration and credential helpers are never involved.
///
/// <list type="number">
///   <item>The credential is requested immediately before the push (a long build has already finished), with its own 60 s timeout.</item>
///   <item><b>409</b> (a credential is already active): stop and say so, with its id, its expiry and the fix. Never retried, never replaced.</item>
///   <item>The push runs with a temporary <c>DOCKER_CONFIG</c> holding only that credential (<see cref="IsolatedDockerSession"/>).</item>
///   <item>If the push fails with an authentication error (and NOT with "requested access to the resource is denied", which is a namespace problem a new credential cannot fix),
///   the credential is revoked, ONE new one is requested (it counts against the hourly budget) and the push is retried once.</item>
///   <item>The digest is the <c>RepoDigests</c> entry of the repository that was pushed, not blindly the first one (which could belong to another registry).</item>
///   <item>Only the credential this run created is revoked, by its id, as soon as the digest is known; and again in <c>finally</c> if that did not happen.</item>
/// </list>
/// </summary>
public sealed partial class RegistryPusher(
    IDockerRunner docker, RegistryApiClient registry, DockerEndpointResolver endpointResolver, TextWriter output, TextWriter error, string? temporaryRoot = null)
{
    private static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Pushes <paramref name="imageWithTag"/> and returns the pinned reference (<c>repository@sha256:...</c>), or null after explaining what went wrong.</summary>
    public async Task<string?> PushAsync(string imageRepository, string imageWithTag, CancellationToken cancellationToken)
    {
        IssuedRegistryCredential? credential = null;
        IsolatedDockerSession? session = null;
        try
        {
            credential = await IssueAsync(cancellationToken);
            if (credential is null) return null;

            var endpoint = await endpointResolver.ResolveAsync(cancellationToken);
            session = await OpenAsync(credential, endpoint, cancellationToken);

            output.WriteLine($"Pushing {imageWithTag}...");
            var push = await docker.RunAsync(["push", imageWithTag], session.Environment, output, error, null, cancellationToken);
            if (push.ExitCode != 0 && IsAuthenticationFailure(push.Stderr))
            {
                error.WriteLine("The registry did not accept the credential. Requesting a new one and trying once more...");
                await RevokeAsync(credential);
                credential = null;
                await DisposeSessionAsync(session);
                session = null;

                credential = await IssueAsync(cancellationToken);
                if (credential is null) return null;
                session = await OpenAsync(credential, endpoint, cancellationToken);
                push = await docker.RunAsync(["push", imageWithTag], session.Environment, output, error, null, cancellationToken);
            }

            if (push.ExitCode != 0)
            {
                error.WriteLine($"'docker push' failed (exit {push.ExitCode}).");
                if (push.Stderr.Contains("requested access to the resource is denied", StringComparison.OrdinalIgnoreCase))
                    error.WriteLine($"The registry refused access to {imageRepository}. Check that the image in awid.toml is in your own namespace ({credential.RepositoryPrefix}/...).");
                return null;
            }

            output.WriteLine("Resolving image digest...");
            var inspect = await docker.RunAsync(["inspect", "--format", "{{json .RepoDigests}}", imageWithTag], session.Environment, null, error, null, cancellationToken);
            var imageRef = inspect.ExitCode == 0 ? SelectDigest(inspect.Stdout, imageRepository) : null;
            if (imageRef is null)
            {
                error.WriteLine("Could not determine the image digest after the push.");
                error.WriteLine($"Looked for a digest of {imageRepository} in the image's RepoDigests.");
                return null;
            }

            // The image is in the registry and pinned: the credential has done its job. Destroy it now, not in half an hour.
            if (await RevokeAsync(credential)) credential = null;
            return imageRef;
        }
        finally
        {
            if (session is not null) await DisposeSessionAsync(session);
            if (credential is not null) await RevokeAsync(credential);   // an error or Ctrl+C before the revoke above: never leave it for the expiry
        }
    }

    // ---- credential ---------------------------------------------------------------------------------------------------------

    private async Task<IssuedRegistryCredential?> IssueAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await registry.IssueAsync(cancellationToken);
        }
        catch (RegistryApiException e)
        {
            error.WriteLine(Explain(e));
            return null;
        }
    }

    private async Task<IsolatedDockerSession> OpenAsync(IssuedRegistryCredential credential, DockerEndpoint endpoint, CancellationToken cancellationToken) =>
        endpoint.Kind == DockerEndpointKind.NeedsUserConfig
            ? await IsolatedDockerSession.CreateInUserConfigAsync(docker, credential.Registry, credential.Username, credential.Password, error, cancellationToken)
            : IsolatedDockerSession.Create(credential.Registry, credential.Username, credential.Password, endpoint, temporaryRoot);

    private async Task DisposeSessionAsync(IsolatedDockerSession session)
    {
        await session.DisposeAsync();
        if (session.CleanupWarning is { } warning) error.WriteLine(warning);
    }

    /// <summary>Revokes our own credential by id. True when it is gone (or already going); false (with a warning) when that could not be confirmed.</summary>
    private async Task<bool> RevokeAsync(IssuedRegistryCredential credential)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RevokeTimeout);
            await registry.RevokeAsync(credential.CredentialId, timeout.Token);
            return true;
        }
        catch (Exception e) when (e is RegistryApiException or OperationCanceledException)
        {
            error.WriteLine($"Warning: could not revoke the temporary registry credential ({credential.CredentialId}); it expires at {credential.ExpiresAt.ToLocalTime():HH:mm}. Run 'awid deploy registry revoke' to remove it now.");
            return false;
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------

    /// <summary>The user-facing explanation of a refused credential request. Never contains a password (there is none in a failure).</summary>
    public static string Explain(RegistryApiException e) => e.Code switch
    {
        "REGISTRY_CREDENTIAL_ACTIVE" =>
            $"A registry credential is already active (id {e.CredentialId}{(e.ExpiresAt is { } when ? $", expires {when.ToLocalTime():HH:mm}" : ", still being created")}). 'awid deploy push' never replaces a credential." + Environment.NewLine
            + "Wait until it expires, or run 'awid deploy registry revoke' to remove it now.",
        "REGISTRY_RATE_LIMITED" => $"Too many registry credentials were requested recently. Try again in {Wait(e.RetryAfter)}.",
        "REGISTRY_PAUSED" => $"Registry access is temporarily paused by the platform operator. Try again {Wait(e.RetryAfter, "later", "in ")}.",
        "REGISTRY_CAPACITY" or "REGISTRY_UNAVAILABLE" => $"The registry is busy or unavailable right now. Try again {Wait(e.RetryAfter, "shortly", "in ")}.",
        "REGISTRY_ERROR" => "The platform could not issue a registry credential. Try again later; if it keeps happening, contact support.",
        "EMAIL_NOT_VERIFIED" => "Your email address is not verified. Check your inbox for the verification email, or run 'awid resend-verification'.",
        "DEPLOY_ACCESS_REQUIRED" => "AWID Deploy needs an active Starter, Pro or Business plan, and this account has none (or its last payment did not go through). Choose a plan in the dashboard under Plans and billing.",
        _ => e.Message,
    };

    private static string Wait(TimeSpan? span, string unknown = "a little while", string prefix = "") =>
        span is not { } s ? unknown : prefix + (s.TotalMinutes >= 2 ? $"{Math.Ceiling(s.TotalMinutes)} minutes" : $"{Math.Max(1, Math.Ceiling(s.TotalSeconds))} seconds");

    /// <summary>An authentication failure a fresh credential could fix. "Access denied" (a namespace problem) deliberately is not one.</summary>
    public static bool IsAuthenticationFailure(string stderr) =>
        !stderr.Contains("requested access to the resource is denied", StringComparison.OrdinalIgnoreCase)
        && (stderr.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) || stderr.Contains("authentication required", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The pinned reference of the repository that was pushed, from <c>docker inspect --format '{{json .RepoDigests}}'</c>. Only an entry of exactly
    /// <c>{repository}@sha256:{64 hex}</c> counts: a digest that belongs to another registry or repository (RepoDigests lists every one the image was pushed to) is ignored.
    /// Null when there is none, or when there are several different digests for it.
    /// </summary>
    public static string? SelectDigest(string repoDigestsJson, string imageRepository)
    {
        string?[]? entries;
        try
        {
            entries = JsonSerializer.Deserialize<string?[]>(repoDigestsJson);
        }
        catch (JsonException)
        {
            return null;
        }

        var matches = (entries ?? []).Where(e => e is not null && e.StartsWith(imageRepository + "@sha256:", StringComparison.OrdinalIgnoreCase) && DigestReference().IsMatch(e)).Distinct(StringComparer.Ordinal).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    [GeneratedRegex("^[^@]+@sha256:[0-9a-f]{64}$")]
    private static partial Regex DigestReference();
}
