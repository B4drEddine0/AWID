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

public sealed record DeployEntitlement(
    int MaxDeployments,
    int MaxMemoryMb,
    double MaxCpuCores,
    int MaxDiskMb);

public sealed record EntitlementsResponse(
    string UserId,
    DeployEntitlement? Deploy);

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
    // Beta entitlements (private beta allowlist — no charge).
    private static readonly DeployEntitlement BetaEntitlements = new(
        MaxDeployments: 2,
        MaxMemoryMb: 256,
        MaxCpuCores: 0.5,
        MaxDiskMb: 512);

    // Subscription plan limits. The plan name is stored in subscriptions.plan.
    private static readonly Dictionary<string, DeployEntitlement> PlanLimits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["starter"] = new(MaxDeployments: 2, MaxMemoryMb: 256, MaxCpuCores: 0.5, MaxDiskMb: 512),
        ["pro"] = new(MaxDeployments: 5, MaxMemoryMb: 512, MaxCpuCores: 1.0, MaxDiskMb: 2048),
    };

    public static void MapInternalApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/internal")
            .AddEndpointFilter<ServiceTokenAuthFilter>();

        group.MapPost("/validate-token", ValidateTokenAsync);
        group.MapGet("/users/{userId}/entitlements", GetEntitlementsAsync);
        group.MapPost("/usage", RecordUsageAsync);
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
    /// Returns the product entitlements for a user.
    /// The <c>deploy</c> field is non-null only when the user has an active <see cref="BetaEntitlement"/>
    /// for the "deploy" product. After M7 (billing), this will also check subscriptions.
    /// </summary>
    private static async Task<IResult> GetEntitlementsAsync(
        string userId,
        AwidDbContext db,
        CancellationToken ct)
    {
        if (!Guid.TryParse(userId, out var id))
        {
            return Results.NotFound();
        }

        var user = await db.Users.FindAsync([id], ct);
        if (user is null)
        {
            return Results.NotFound();
        }

        var now = DateTimeOffset.UtcNow;

        // 1. Check beta allowlist (highest priority — overrides any subscription).
        var hasBetaAccess = await db.BetaEntitlements
            .AnyAsync(b => b.UserId == id && b.Product == "deploy" && b.RevokedAt == null, ct);

        if (hasBetaAccess)
        {
            return Results.Ok(new EntitlementsResponse(UserId: userId, Deploy: BetaEntitlements));
        }

        // 2. Check active subscriptions (M7 billing path).
        var activeSub = await db.Subscriptions
            .Where(s => s.UserId == id
                && s.Product == "deploy"
                && s.StartsAt <= now
                && s.EndsAt > now
                && s.CanceledAt == null)
            .OrderByDescending(s => s.EndsAt) // Most recently-ending sub wins
            .FirstOrDefaultAsync(ct);

        if (activeSub is not null && PlanLimits.TryGetValue(activeSub.Plan, out var planLimits))
        {
            return Results.Ok(new EntitlementsResponse(UserId: userId, Deploy: planLimits));
        }

        return Results.Ok(new EntitlementsResponse(UserId: userId, Deploy: null));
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
