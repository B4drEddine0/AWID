using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Awid.ControlPlane.Data;

namespace Awid.Gateway.ControlPlane;

public sealed record GrantBetaEntitlementRequest(string? UserId, string? Product, string? Note);
public sealed record GrantSubscriptionRequest(string? UserId, string? Product, string? Plan, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string? ExternalRef);

/// <summary>
/// Operator endpoints for managing private beta entitlements.
/// Authentication mirrors <see cref="Tunnels.OperatorEndpoints"/>: raw bearer token is SHA-256 hashed
/// and compared against <see cref="GatewayOptions.OperatorTokenSha256"/> using constant-time equality.
/// When no operator token is configured these endpoints return 404.
/// </summary>
public static class OperatorBetaEndpoints
{
    private static readonly string[] AllowedProducts = ["deploy"];
    private static readonly string[] AllowedPlans = [.. PlanCatalog.All.Select(p => p.Id)];

    public static void MapOperatorBetaApi(this WebApplication app)
    {
        app.MapPost("/api/operator/beta-entitlements", GrantAsync)
            .RequireRateLimiting(GatewayApplication.SensitivePolicy);

        app.MapDelete("/api/operator/beta-entitlements/{userId}/{product}", RevokeAsync)
            .RequireRateLimiting(GatewayApplication.SensitivePolicy);

        // Subscription management (M7 billing path).
        app.MapPost("/api/operator/subscriptions", GrantSubscriptionAsync)
            .RequireRateLimiting(GatewayApplication.SensitivePolicy);

        app.MapDelete("/api/operator/subscriptions/{subscriptionId:guid}", CancelSubscriptionAsync)
            .RequireRateLimiting(GatewayApplication.SensitivePolicy);
    }

    private static async Task<IResult> GrantAsync(
        GrantBetaEntitlementRequest body,
        HttpContext context,
        AwidDbContext db,
        IOptions<GatewayOptions> options,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (AuthOperator(context, options.Value, loggers) is { } reject) return reject;

        if (!Guid.TryParse(body.UserId, out var userId))
        {
            return Results.BadRequest(new { error = "userId must be a valid GUID." });
        }

        var product = body.Product?.ToLowerInvariant();
        if (!AllowedProducts.Contains(product))
        {
            return Results.BadRequest(new { error = $"product must be one of: {string.Join(", ", AllowedProducts)}." });
        }

        var user = await db.Users.FindAsync([userId], ct);
        if (user is null)
        {
            return Results.NotFound(new { error = "User not found." });
        }

        // Idempotent: if an active entitlement already exists, return 200 (not 201).
        var existing = await db.BetaEntitlements
            .FirstOrDefaultAsync(b => b.UserId == userId && b.Product == product && b.RevokedAt == null, ct);
        if (existing is not null)
        {
            return Results.Ok(new { message = "Entitlement already active.", entitlementId = existing.Id });
        }

        var entitlement = new BetaEntitlement
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            Product = product!,
            GrantedAt = DateTimeOffset.UtcNow,
            GrantedBy = body.Note?.Trim(),
        };
        db.BetaEntitlements.Add(entitlement);
        await db.SaveChangesAsync(ct);

        loggers.CreateLogger(typeof(OperatorBetaEndpoints).FullName!)
            .LogInformation("Operator granted {Product} beta access to user {UserId}", product, userId);
        return Results.Created($"/api/operator/beta-entitlements/{userId}/{product}", new { entitlementId = entitlement.Id });
    }

    private static async Task<IResult> RevokeAsync(
        string userId,
        string product,
        HttpContext context,
        AwidDbContext db,
        IOptions<GatewayOptions> options,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (AuthOperator(context, options.Value, loggers) is { } reject) return reject;

        if (!Guid.TryParse(userId, out var id))
        {
            return Results.NotFound();
        }

        var productNorm = product.ToLowerInvariant();
        var entitlement = await db.BetaEntitlements
            .FirstOrDefaultAsync(b => b.UserId == id && b.Product == productNorm && b.RevokedAt == null, ct);

        if (entitlement is null)
        {
            return Results.NotFound();
        }

        entitlement.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        loggers.CreateLogger(typeof(OperatorBetaEndpoints).FullName!)
            .LogInformation("Operator revoked {Product} beta access from user {UserId}", productNorm, id);
        return Results.NoContent();
    }

    private static async Task<IResult> GrantSubscriptionAsync(
        GrantSubscriptionRequest body,
        HttpContext context,
        AwidDbContext db,
        IOptions<GatewayOptions> options,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (AuthOperator(context, options.Value, loggers) is { } reject) return reject;

        if (!Guid.TryParse(body.UserId, out var userId))
            return Results.BadRequest(new { error = "userId must be a valid GUID." });

        var product = body.Product?.ToLowerInvariant();
        if (!AllowedProducts.Contains(product))
            return Results.BadRequest(new { error = $"product must be one of: {string.Join(", ", AllowedProducts)}." });

        var plan = body.Plan?.ToLowerInvariant();
        if (!AllowedPlans.Contains(plan))
            return Results.BadRequest(new { error = $"plan must be one of: {string.Join(", ", AllowedPlans)}." });

        var now = DateTimeOffset.UtcNow;
        var startsAt = body.StartsAt ?? now;
        var endsAt = body.EndsAt;
        if (endsAt is null || endsAt <= startsAt)
            return Results.BadRequest(new { error = "endsAt must be set and must be after startsAt." });

        var user = await db.Users.FindAsync([userId], ct);
        if (user is null)
            return Results.NotFound(new { error = "User not found." });

        var sub = new Subscription
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            Product = product!,
            Plan = plan!,
            StartsAt = startsAt,
            EndsAt = endsAt.Value,
            ExternalRef = body.ExternalRef?.Trim(),
            CreatedAt = DateTimeOffset.UtcNow,   // an operator's grant: active, source "admin" (the defaults)
        };
        db.Subscriptions.Add(sub);
        await db.SaveChangesAsync(ct);

        loggers.CreateLogger(typeof(OperatorBetaEndpoints).FullName!)
            .LogInformation("Operator granted {Product}/{Plan} subscription to user {UserId} until {EndsAt}",
                product, plan, userId, endsAt);

        return Results.Created($"/api/operator/subscriptions/{sub.Id}", new { subscriptionId = sub.Id });
    }

    private static async Task<IResult> CancelSubscriptionAsync(
        Guid subscriptionId,
        HttpContext context,
        AwidDbContext db,
        IOptions<GatewayOptions> options,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (AuthOperator(context, options.Value, loggers) is { } reject) return reject;

        var sub = await db.Subscriptions.FindAsync([subscriptionId], ct);
        if (sub is null || sub.CanceledAt is not null)
            return Results.NotFound();

        sub.CanceledAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        loggers.CreateLogger(typeof(OperatorBetaEndpoints).FullName!)
            .LogInformation("Operator canceled subscription {SubscriptionId}", subscriptionId);
        return Results.NoContent();
    }

    /// <summary>Validates the operator bearer token. Returns a rejection result or null if valid.</summary>
    internal static IResult? AuthOperator(HttpContext context, GatewayOptions options, ILoggerFactory loggers)
    {
        var configured = options.OperatorTokenSha256;
        if (string.IsNullOrEmpty(configured))
        {
            return Results.NotFound();
        }

        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : "";

        if (token.Length == 0)
        {
            return Results.Unauthorized();
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(configured)))
        {
            loggers.CreateLogger(typeof(OperatorBetaEndpoints).FullName!)
                .LogWarning("Rejected operator beta request from {RemoteIp}: wrong token", context.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }

        return null;
    }
}
