using Awid.ControlPlane;
using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Billing;

public sealed record PlanChangeRequest(string? Plan);

/// <summary>
/// <c>GET /api/plans</c> (public: what the pricing page shows), <c>GET /api/billing</c> and <c>POST /api/billing/plan</c> (the signed-in user's plan, subscription, invoices and plan
/// changes), and <c>POST /api/billing/webhooks/{provider}</c> (verified provider events; 404 while no provider is integrated). No payment details ever pass through these.
/// </summary>
public static class BillingEndpoints
{
    public static void MapBillingApi(this WebApplication app)
    {
        app.MapGet("/api/plans", PlansAsync);

        var billing = app.MapGroup("/api/billing").AddEndpointFilter(ApiEndpoints.RequireCsrfHeader);
        billing.MapGet("", OverviewAsync).RequireAuthorization();
        billing.MapPost("/plan", ChangePlanAsync).RequireAuthorization().RequireRateLimiting(GatewayApplication.SensitivePolicy);

        // Webhooks come from the provider, not a browser: no session, no CSRF header; the provider implementation verifies them.
        app.MapPost("/api/billing/webhooks/{provider}", WebhookAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
    }

    private static async Task<object> CatalogAsync(Admin.PlatformSettings settings, IPaymentProvider provider, CancellationToken ct)
    {
        // ONE read of the (small) settings table: this is also answered to anonymous visitors.
        var values = await settings.GetAllAsync(ct);
        var plans = PlanCatalog.All.Select(p => new
        {
            p.Id, p.Name, p.Audience, p.Paid, p.Prices, p.Limits, p.Policies,
            available = values[Admin.PlatformSettings.PlanAvailable(p.Id)] == "true",
        });
        return new { plans, paymentsAvailable = provider.IsAvailable, currency = "MAD" };
    }

    private static async Task<IResult> PlansAsync(HttpContext http, Admin.PlatformSettings settings, IPaymentProvider provider, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "public, max-age=60";
        return Results.Ok(await CatalogAsync(settings, provider, ct));
    }

    private static async Task<IResult> OverviewAsync(HttpContext http, AwidDbContext db, BillingService billing, DeployEntitlementResolver resolver, Admin.PlatformSettings settings, IPaymentProvider provider, CancellationToken ct)
    {
        var userId = http.User.GetUserId();
        var entitlement = await resolver.ResolveAsync(userId, ct);
        var current = await billing.CurrentAsync(userId, ct);
        var invoices = await db.Invoices.AsNoTracking().Where(i => i.UserId == userId).OrderByDescending(i => i.CreatedAt).Take(24)
            .Select(i => new { i.Number, i.Status, i.Plan, i.AmountMinor, i.Currency, i.PeriodStart, i.PeriodEnd, i.CreatedAt, i.PaidAt }).ToListAsync(ct);
        return Results.Ok(new
        {
            access = entitlement?.Access ?? "none",
            plan = entitlement?.Plan,
            limits = entitlement?.Limits,
            subscription = current is null ? null : new { current.Plan, current.Status, current.Source, current.StartsAt, current.EndsAt, current.ScheduledPlan },
            invoices,
            catalog = await CatalogAsync(settings, provider, ct),
        });
    }

    private static async Task<IResult> ChangePlanAsync(PlanChangeRequest body, HttpContext http, BillingService billing, IOptions<ControlPlaneOptions> controlPlane, CancellationToken ct)
    {
        var email = http.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? "";
        var returnUrl = $"{controlPlane.Value.DashboardUrl?.TrimEnd('/')}/dashboard/billing";
        var result = await billing.RequestPlanChangeAsync(http.User.GetUserId(), email, body.Plan, returnUrl, ct);
        return result.Kind switch
        {
            "invalid" => Results.ValidationProblem(new Dictionary<string, string[]> { ["plan"] = [result.Message] }),
            "unavailable" => Results.Problem(result.Message, statusCode: 409, title: "Plan not available"),
            _ => Results.Ok(result),
        };
    }

    private static async Task<IResult> WebhookAsync(string provider, HttpContext http, IPaymentProvider payments, BillingService billing, ILogger<BillingService> logger, CancellationToken ct)
    {
        if (!payments.IsAvailable || !string.Equals(provider, payments.Name, StringComparison.Ordinal)) return Results.NotFound();
        var verified = await payments.VerifyWebhookAsync(http.Request, ct);
        if (verified is null)
        {
            logger.LogWarning("A {Provider} webhook could not be verified; it was ignored.", provider);
            return Results.BadRequest();
        }
        if (!await billing.ApplyAsync(verified, ct)) logger.LogWarning("A verified {Provider} event {Ref} matches no subscription; ignored.", provider, verified.ProviderPaymentRef);
        return Results.Ok();
    }
}
