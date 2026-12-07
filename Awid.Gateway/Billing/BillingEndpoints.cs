using Awid.ControlPlane;
using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Billing;

/// <param name="AcceptedPolicyVersion">The version of the Terms and the Refund policy the customer accepted; required for a purchase and it must equal the server's current version.</param>
public sealed record PlanChangeRequest(string? Plan, string? AcceptedPolicyVersion = null);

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
        billing.MapGet("/checkout-config", CheckoutConfigAsync).RequireAuthorization();

        // Webhooks come from the provider, not a browser: no session, no CSRF header; the provider implementation verifies the signature on the raw body.
        app.MapPost("/api/billing/webhooks/{provider}", WebhookAsync).RequireRateLimiting(GatewayApplication.WebhookPolicy);
    }

    /// <summary>
    /// The plans, each with whether it is offered now, in the CHARGED currency (USD), plus how to show an APPROXIMATE dirham amount next to it: <c>display</c> is a conversion for
    /// orientation only (never charged), with its source and date, or the configured fixed rate labelled as such.
    /// </summary>
    private static async Task<object> CatalogAsync(Admin.PlatformSettings settings, IPaymentProvider provider, ExchangeRateService rates, CancellationToken ct)
    {
        // ONE read of the (small) settings table: this is also answered to anonymous visitors.
        var values = await settings.GetAllAsync(ct);
        var plans = PlanCatalog.All.Select(p => new
        {
            p.Id, p.Name, p.Audience, p.Paid, p.Prices, p.Limits, p.Policies,
            available = values[Admin.PlatformSettings.PlanAvailable(p.Id)] == "true",
        });
        var mad = await rates.GetAsync(ct);
        var display = new
        {
            // Rounded to what the page shows: this endpoint is the pricing page's, not a source of exchange rates (the source's terms forbid redistributing its data).
            currency = "MAD", symbol = "د.م.", approximate = true, perUsd = Math.Round(mad.MadPerUsd, 2), asOf = mad.AsOf, source = mad.Source, sourceUrl = mad.SourceUrl, live = mad.Live,
        };
        return new { plans, paymentsAvailable = provider.IsAvailable, currency = PlanCatalog.ChargeCurrency, display };
    }

    private static async Task<IResult> PlansAsync(HttpContext http, Admin.PlatformSettings settings, IPaymentProvider provider, ExchangeRateService rates, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "public, max-age=60";
        return Results.Ok(await CatalogAsync(settings, provider, rates, ct));
    }

    private static async Task<IResult> OverviewAsync(HttpContext http, AwidDbContext db, BillingService billing, DeployEntitlementResolver resolver, Admin.PlatformSettings settings, IPaymentProvider provider, ExchangeRateService rates, CancellationToken ct)
    {
        var userId = http.User.GetUserId();
        var entitlement = await resolver.ResolveAsync(userId, ct);
        var current = await billing.CurrentAsync(userId, ct);
        var pending = await billing.PendingCheckoutAsync(userId, ct);
        var invoices = await db.Invoices.AsNoTracking().Where(i => i.UserId == userId).OrderByDescending(i => i.CreatedAt).Take(24)
            .Select(i => new { i.Number, i.Status, i.Plan, i.AmountMinor, i.Currency, i.PeriodStart, i.PeriodEnd, i.CreatedAt, i.PaidAt }).ToListAsync(ct);
        return Results.Ok(new
        {
            access = entitlement?.Access ?? "none",
            plan = entitlement?.Plan,
            limits = entitlement?.Limits,
            subscription = current is null ? null : new { current.Plan, current.Status, current.Source, current.StartsAt, current.EndsAt, current.ScheduledPlan },
            invoices,
            // A checkout started and not paid yet (choosing the plan again starts a fresh one). It grants nothing until a verified payment.
            pendingCheckout = pending is null ? null : new { pending.Plan, pending.CreatedAt },
            catalog = await CatalogAsync(settings, provider, rates, ct),
            // The version of the Terms and the Refund policy a purchase must be accepted under (the dashboard sends back the version it showed).
            policy = new { version = BillingPolicy.Version, documents = BillingPolicy.Documents.Split(',') },
        });
    }

    private static async Task<IResult> ChangePlanAsync(PlanChangeRequest body, HttpContext http, BillingService billing, IOptions<ControlPlaneOptions> controlPlane, CancellationToken ct)
    {
        var email = http.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? "";
        var returnUrl = $"{controlPlane.Value.DashboardUrl?.TrimEnd('/')}/dashboard/billing";
        var result = await billing.RequestPlanChangeAsync(http.User.GetUserId(), email, body.Plan, body.AcceptedPolicyVersion, returnUrl, ct);
        return result.Kind switch
        {
            "invalid" => Results.ValidationProblem(new Dictionary<string, string[]> { ["plan"] = [result.Message] }),
            "unavailable" => Results.Problem(result.Message, statusCode: 409, title: "Plan not available"),
            "acceptance_required" => Results.ValidationProblem(new Dictionary<string, string[]> { ["acceptedPolicyVersion"] = [result.Message] }),
            _ => Results.Ok(result),
        };
    }

    /// <summary>What the checkout page needs to open the provider's checkout (public values: the environment and the client-side token). 404 without a provider that has one.</summary>
    private static IResult CheckoutConfigAsync(IPaymentProvider provider) =>
        provider is Paddle.ICheckoutClient { } client && provider.IsAvailable ? Results.Ok(client.ClientConfiguration) : Results.NotFound();

    /// <summary>
    /// A provider webhook: verified on its raw body (400 when it is not: nothing changes, and a forged or tampered request is never applied), processed exactly once (a delivery that
    /// arrives again answers 200 and changes nothing), and answered 200 once recorded, so the provider stops retrying. An error answers 500: the provider delivers it again.
    /// </summary>
    private static async Task<IResult> WebhookAsync(string provider, HttpContext http, IPaymentProvider payments, BillingService billing, ILogger<BillingService> logger, CancellationToken ct)
    {
        if (!payments.IsAvailable || !string.Equals(provider, payments.Name, StringComparison.Ordinal)) return Results.NotFound();
        var verified = await payments.VerifyWebhookAsync(http.Request, ct);
        if (verified is null) return Results.BadRequest();

        var result = await billing.ProcessWebhookAsync(verified, ct);
        if (result.Duplicate) return Results.Ok(new { received = true, duplicate = true });
        if (result.CancelAtProviderNow.Count > 0) await billing.CancelAtProviderAsync(result.CancelAtProviderNow, result.EventRowId, ct);
        if (PaymentEventOutcomes.NeedsAttention.Contains(result.Outcome))
            logger.LogWarning("The {Provider} event {EventId} ({Type}) needs an administrator: {Outcome}. See Administration, Logs, Billing.", provider, verified.EventId, verified.EventType, result.Outcome);
        return Results.Ok(new { received = true });
    }
}
