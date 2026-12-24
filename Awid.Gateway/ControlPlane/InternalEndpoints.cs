using Microsoft.EntityFrameworkCore;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Services;

namespace Awid.Gateway.ControlPlane;

// ---- Request / response records -----------------------------------------------

public sealed record ValidateTokenRequest(string? AccessToken);

public sealed record ValidateTokenResponse(
    string UserId,
    string Email,
    bool EmailVerified,
    DateTimeOffset? ExpiresAt);

/// <param name="MaxDeployments">The original single count, still sent for a Deploy API that predates <paramref name="MaxSavedProjects"/>: every deployment that is not deleted,
/// i.e. the saved-projects limit. Such a Deploy API enforces it as before (and does not limit starts).</param>
/// <param name="MaxActiveDeployments">How many may run at once (creations and starts are refused above it).</param>
/// <param name="MaxSavedProjects">How many the user may keep, running or stopped (creations are refused above it).</param>
/// <param name="MaxCustomDomains">How many custom domains the user may hold, any state, across deployments (an older Deploy API ignores it).</param>
public sealed record DeployEntitlement(
    int MaxDeployments,
    int MaxMemoryMb,
    double MaxCpuCores,
    int MaxDiskMb,
    int MaxActiveDeployments,
    int MaxSavedProjects,
    int MaxCustomDomains);

/// <summary>
/// <c>Access</c>: "subscription" (an active Starter, Pro or Business plan), "payment_due" (renewal failed: nothing is granted), "suspended" or "none"; <c>Deploy</c> is null unless "subscription".
/// <c>Plan</c> / <c>PlanName</c>: the plan whose limits <c>Deploy</c> carries ("starter", "Starter"), so that a refusal can name it; null without access (an older Deploy API ignores them).
/// </summary>
public sealed record EntitlementsResponse(
    string UserId,
    DeployEntitlement? Deploy,
    string Access = "none",
    string? Plan = null,
    string? PlanName = null);

public sealed record UsageReportRequest(
    string? UserId,
    DateOnly Day,
    string? DeploymentName,
    long ComputeMinutes,
    long BandwidthBytes);

// ---- Endpoint implementations -------------------------------------------------

/// <summary>
/// Private endpoints consumed by the Deploy API (on the Deploy VM).
/// All are gated by <see cref="ServiceTokenAuthFilter"/>; they are unreachable
/// unless <c>Gateway:DeployServiceTokenSha256</c> is configured.
/// </summary>
public static class InternalEndpoints
{
    public static void MapInternalApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/internal")
            .AddEndpointFilter<ServiceTokenAuthFilter>();

        group.MapPost("/validate-token", ValidateTokenAsync);
        group.MapGet("/users/{userId}/entitlements", GetEntitlementsAsync);
        group.MapPost("/usage", RecordUsageAsync);
        group.MapPost("/users/{userId:guid}/registry-credentials", IssueRegistryCredentialAsync);
        group.MapDelete("/users/{userId:guid}/registry-credentials/{credentialId:guid}", RevokeRegistryCredentialAsync);
    }

    /// <summary>
    /// A short-lived push credential for one user's images, for an automatic build of their app. The same gates and limits as the user's own request
    /// (<see cref="Registry.RegistryCredentialService"/>): a verified account with an active plan, one credential at a time, so many per hour.
    /// </summary>
    private static async Task<IResult> IssueRegistryCredentialAsync(
        Guid userId, HttpContext http, AwidDbContext db, Registry.RegistryCredentialService service, Microsoft.Extensions.Options.IOptions<GatewayOptions> options, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!options.Value.Registry.Enabled) return Results.NotFound();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return Results.NotFound();

        var result = await service.IssueAsync(new ApiCaller(user.Id, user.Email, user.EmailVerifiedAt.HasValue), clientAddress: null, ct);
        if (result.Status == Registry.RegistryIssueStatus.Issued)
        {
            return Results.Ok(new
            {
                credentialId = result.Row!.Id, registry = options.Value.Registry.UserFacingHost, username = result.Credential!.Username, password = result.Credential.Password,
                repositoryPrefix = service.RepositoryPrefix(user.Id),
            });
        }
        return Results.StatusCode(result.Status switch
        {
            Registry.RegistryIssueStatus.EmailNotVerified or Registry.RegistryIssueStatus.AccessRequired => StatusCodes.Status403Forbidden,
            Registry.RegistryIssueStatus.ActiveCredential => StatusCodes.Status409Conflict,
            Registry.RegistryIssueStatus.RateLimited => StatusCodes.Status429TooManyRequests,
            _ => StatusCodes.Status503ServiceUnavailable,
        });
    }

    private static async Task<IResult> RevokeRegistryCredentialAsync(Guid userId, Guid credentialId, AwidDbContext db, Registry.RegistryCredentialService service, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return Results.NotFound();
        var result = await service.RevokeAsync(new ApiCaller(user.Id, user.Email, user.EmailVerifiedAt.HasValue), credentialId, clientAddress: null, ct);
        return result.Outcome == Awid.ControlPlane.Registry.RegistryRevokeOutcome.NotFound ? Results.NotFound() : Results.NoContent();
    }

    /// <summary>
    /// Validates an access token and returns the user identity.
    /// The Deploy API calls this to authenticate CLI users.
    /// Returns 401 when the token is missing, malformed, expired, or revoked.
    /// </summary>
    private static async Task<IResult> ValidateTokenAsync(
        ValidateTokenRequest body,
        AccessTokenService tokens,
        CancellationToken ct)
    {
        var token = await tokens.ValidateAsync(body.AccessToken, ct);
        if (token is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(new ValidateTokenResponse(
            UserId: token.UserId.ToString(),
            Email: token.User.Email,
            EmailVerified: token.User.EmailVerifiedAt.HasValue,
            ExpiresAt: token.ExpiresAt));
    }

    /// <summary>
    /// Returns the product entitlements for a user, decided by <see cref="DeployEntitlementResolver"/> (the same decision <c>GET /api/me/deploy</c> shows):
    /// an active beta entitlement, else an active subscription, else the free preview when it is enabled and the account qualifies, else nothing.
    /// The <c>deploy</c> field is null when there is none (<c>access</c> is then "none"); 404 for an unknown user.
    /// </summary>
    private static async Task<IResult> GetEntitlementsAsync(
        string userId,
        DeployEntitlementResolver resolver,
        CancellationToken ct)
    {
        if (!Guid.TryParse(userId, out var id))
        {
            return Results.NotFound();
        }

        var entitlement = await resolver.ResolveAsync(id, ct);
        if (entitlement is null)
        {
            return Results.NotFound();
        }

        var limits = entitlement.Limits;
        return Results.Ok(new EntitlementsResponse(
            UserId: userId,
            Deploy: limits is null ? null : new DeployEntitlement(limits.MaxDeployments, limits.MaxMemoryMb, limits.MaxCpuCores, limits.MaxDiskMb,
                limits.MaxActiveDeployments, limits.MaxSavedProjects, limits.MaxCustomDomains),
            Access: entitlement.Access,
            Plan: limits is null ? null : entitlement.Plan,
            PlanName: limits is null ? null : PlanCatalog.Find(entitlement.Plan)?.Name));
    }

    /// <summary>
    /// Records Deploy usage deltas from the Deploy API.
    /// Upserts into <c>UsageDaily</c> using the (UserId, Day, DeploymentName) composite key.
    /// </summary>
    private static async Task<IResult> RecordUsageAsync(
        UsageReportRequest body,
        AwidDbContext db,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(body.UserId) || !Guid.TryParse(body.UserId, out var userId))
        {
            return Results.BadRequest(new { error = "userId is required and must be a valid GUID." });
        }

        if (string.IsNullOrEmpty(body.DeploymentName))
        {
            return Results.BadRequest(new { error = "deploymentName is required." });
        }

        // Upsert: increment Deploy-specific columns, leave tunnel columns untouched.
        var row = await db.UsageDaily
            .FirstOrDefaultAsync(u => u.UserId == userId && u.Day == body.Day && u.Subdomain == body.DeploymentName, ct);

        if (row is null)
        {
            row = new UsageDaily
            {
                UserId = userId,
                Day = body.Day,
                Subdomain = body.DeploymentName,
                ComputeMinutes = body.ComputeMinutes,
                DeployBandwidthBytes = body.BandwidthBytes,
            };
            db.UsageDaily.Add(row);
        }
        else
        {
            row.ComputeMinutes = (row.ComputeMinutes ?? 0) + body.ComputeMinutes;
            row.DeployBandwidthBytes = (row.DeployBandwidthBytes ?? 0) + body.BandwidthBytes;
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok();
    }
}
