using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// HTTP client for the Core private API endpoints exposed by the AWID Gateway.
/// Used to validate user tokens and check entitlements.
/// </summary>
public sealed class CoreApiClient(IHttpClientFactory httpClientFactory, IOptions<DeployOptions> options) : IPushCredentials
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Validates the user's session token and returns their identity, or null if invalid.
    /// </summary>
    public async Task<UserIdentity?> ValidateTokenAsync(string bearerToken, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("core-api");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.Value.CoreUrl}/api/internal/validate-token");
        request.Headers.Add("Authorization", $"Bearer {options.Value.DeployCoreServiceSecret}");
        request.Content = JsonContent.Create(new { token = bearerToken }, options: JsonOptions);

        using var response = await client.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
            return null;

        return await response.Content.ReadFromJsonAsync<UserIdentity>(JsonOptions, ct);
    }

    /// <summary>
    /// Returns the Deploy entitlements for the given user, or null when the Core ANSWERED that they have none (200 with no <c>deploy</c> limits).
    /// Any other answer (the Core rejected our service token, the internal API is off, an error, a redirect) is NOT "no access": it throws
    /// <see cref="CoreApiException"/>, so that a platform problem is never presented to a user as a refusal of their account (a wrong service secret once
    /// showed as "Beta access required"). A transport failure throws <see cref="HttpRequestException"/> as before.
    /// </summary>
    public async Task<DeployEntitlements?> GetEntitlementsAsync(Guid userId, CancellationToken ct) => (await GetEntitlementsWithAccessAsync(userId, ct)).Entitlements;

    /// <summary>The entitlements and where they come from (<c>access</c>: beta, subscription, preview, suspended or none). Throws like <see cref="GetEntitlementsAsync"/>.</summary>
    public async Task<(DeployEntitlements? Entitlements, string? Access)> GetEntitlementsWithAccessAsync(Guid userId, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("core-api");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{options.Value.CoreUrl}/api/internal/users/{userId}/entitlements");
        request.Headers.Add("Authorization", $"Bearer {options.Value.DeployCoreServiceSecret}");

        using var response = await client.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
            throw new CoreApiException(response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<EntitlementsResponse>(JsonOptions, ct);
        return (body?.Deploy is { } deploy ? deploy with { Plan = body.Plan, PlanName = body.PlanName } : null, body?.Access);
    }

    /// <summary>
    /// Reports one deployment's usage for one day, in the shape of the Gateway's <c>POST /api/internal/usage</c> (userId, day, deploymentName,
    /// computeMinutes, bandwidthBytes; the Gateway adds the numbers to that day's row). Returns only when the Gateway accepted the report (a 2xx answer).
    /// Any other answer throws <see cref="HttpRequestException"/> (with <see cref="HttpRequestException.StatusCode"/>), as does a transport failure, so a caller
    /// can never mistake a report the Gateway refused for one it recorded.
    /// </summary>
    public async Task RecordUsageAsync(Guid userId, string deploymentName, DateOnly day, long computeMinutes, long bandwidthBytes, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("core-api");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.Value.CoreUrl}/api/internal/usage");
        request.Headers.Add("Authorization", $"Bearer {options.Value.DeployCoreServiceSecret}");
        request.Content = JsonContent.Create(new
        {
            userId,
            day,
            deploymentName,
            computeMinutes,
            bandwidthBytes,
        }, options: JsonOptions);

        using var response = await client.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>A push credential for the images of <paramref name="userId"/>, under the Core's own gates and limits (an active plan, one at a time, so many per hour).</summary>
    public async Task<PushCredential> IssueAsync(Guid userId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.Value.CoreUrl}/api/internal/users/{userId}/registry-credentials");
        request.Headers.Add("Authorization", $"Bearer {options.Value.DeployCoreServiceSecret}");
        HttpResponseMessage response;
        try { response = await httpClientFactory.CreateClient("core-api").SendAsync(request, ct); }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) { throw new PushCredentialException("The registry could not be reached. Try again.", retry: true); }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<PushCredential>(JsonOptions, ct) ?? throw new PushCredentialException("The registry did not answer properly. Try again.", retry: true);
            throw (int)response.StatusCode switch
            {
                409 => new PushCredentialException("A push of yours is using the registry. The build starts when it has finished.", retry: true),
                429 => new PushCredentialException("Too many pushes in the last hour. Try again later.", retry: true),
                403 => new PushCredentialException("AWID Deploy needs an active Starter, Pro or Business subscription.", retry: false),
                _ => new PushCredentialException("The registry is temporarily unavailable. Try again.", retry: true),
            };
        }
    }

    public async Task RevokeAsync(Guid userId, Guid credentialId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{options.Value.CoreUrl}/api/internal/users/{userId}/registry-credentials/{credentialId}");
        request.Headers.Add("Authorization", $"Bearer {options.Value.DeployCoreServiceSecret}");
        using var response = await httpClientFactory.CreateClient("core-api").SendAsync(request, ct);
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
    }

    private sealed record EntitlementsResponse(DeployEntitlements? Deploy, string? Access = null, string? Plan = null, string? PlanName = null);
}

/// <summary>
/// The Core answered an entitlement lookup with something other than an entitlement decision. The message names the status and what it usually means; it never contains a token.
/// </summary>
public sealed class CoreApiException(System.Net.HttpStatusCode status) : Exception(Describe(status))
{
    public System.Net.HttpStatusCode StatusCode { get; } = status;

    private static string Describe(System.Net.HttpStatusCode status) => (int)status switch
    {
        401 or 403 => $"The Core answered {(int)status} to the entitlement lookup: it rejected the Deploy API's service token (Deploy:DeployCoreServiceSecret must be the value whose SHA-256 is Gateway:DeployServiceTokenSha256).",
        404 => "The Core answered 404 to the entitlement lookup: its internal API is switched off (Gateway:DeployServiceTokenSha256 is not set) or it does not know the user.",
        >= 300 and < 400 => $"The Core answered {(int)status} (a redirect) to the entitlement lookup; check Deploy:CoreUrl. The redirect was not followed.",
        _ => $"The Core answered {(int)status} to the entitlement lookup.",
    };
}

public sealed record UserIdentity
{
    public required Guid UserId { get; init; }
    public required string Email { get; init; }
    public required bool EmailVerified { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// A user's Deploy limits as the Core (Gateway) sends them. Two counts are enforced independently: <see cref="ActiveDeploymentLimit"/> (deployments that run; a creation and a
/// start are refused above it) and <see cref="SavedProjectLimit"/> (deployments kept, running or stopped; a creation is refused above it).
/// A Core that predates the two counts sends only <see cref="MaxDeployments"/>; both then fall back to it, which is exactly the earlier rule (every deployment that is not deleted
/// counts, and all of them may run).
/// </summary>
public sealed record DeployEntitlements
{
    /// <summary>The original single count: every deployment that is not deleted (the saved-projects limit).</summary>
    public required int MaxDeployments { get; init; }
    public required int MaxMemoryMb { get; init; }
    public required double MaxCpuCores { get; init; }
    public required int MaxDiskMb { get; init; }

    /// <summary>How many may run at once; absent from an older Core.</summary>
    public int? MaxActiveDeployments { get; init; }

    /// <summary>How many may be kept, running or stopped; absent from an older Core.</summary>
    public int? MaxSavedProjects { get; init; }

    /// <summary>How many custom domains the user may hold (any state, not removed); absent from an older Core, which grants none.</summary>
    public int? MaxCustomDomains { get; init; }

    /// <summary>The plan these limits come from ("starter"), and its name ("Starter"), when the Core says it (an older Core does not): only used to word refusals.</summary>
    public string? Plan { get; init; }
    public string? PlanName { get; init; }

    /// <summary>The custom-domain allowance in force.</summary>
    public int CustomDomainLimit => Math.Max(0, MaxCustomDomains ?? 0);

    /// <summary>The saved-projects limit in force.</summary>
    public int SavedProjectLimit => MaxSavedProjects ?? MaxDeployments;

    /// <summary>The active-deployment limit in force (never above the saved-projects limit: a deployment must exist to run).</summary>
    public int ActiveDeploymentLimit => Math.Min(MaxActiveDeployments ?? SavedProjectLimit, SavedProjectLimit);
}
