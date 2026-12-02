using System.Text.RegularExpressions;
using Awid.Gateway.ControlPlane;

namespace Awid.Gateway.Billing;

/// <summary>
/// The Paddle SANDBOX settings (<c>Billing:Paddle</c>). With all three credentials set (and outside Production), the Paddle provider replaces <see cref="NoPaymentProvider"/>.
/// <list type="bullet">
///   <item><b>Catalog identifiers</b> (not secrets): <see cref="ProductId"/> and one monthly USD price per paid plan in <see cref="Prices"/>. They are in the local development
///     configuration.</item>
///   <item><b>Credentials</b> (secrets, NEVER in a committed file; set them as environment variables or user secrets, e.g. <c>Billing__Paddle__ApiKey</c>): <see cref="ApiKey"/>,
///     <see cref="WebhookSecret"/> and <see cref="ClientToken"/>. Only sandbox credentials are accepted: a Live API key or client token stops the Gateway at startup.</item>
/// </list>
/// SANDBOX ONLY: the Gateway refuses to start when the section names any other environment, holds a Live credential, or is set at all in the Production environment (a sandbox
/// provider in production would let anyone "pay" for a plan with a test card). The API host is fixed to the sandbox's (<see cref="ApiBaseUrl"/>) and cannot be configured.
/// Validation messages never repeat a configured value.
/// </summary>
public sealed partial class PaddleCatalogOptions
{
    public const string SectionName = "Billing:Paddle";
    public const string Sandbox = "sandbox";

    /// <summary>The only Paddle API this build talks to.</summary>
    public const string ApiBaseUrl = "https://sandbox-api.paddle.com";

    /// <summary>Must be <c>sandbox</c> when the section is present.</summary>
    public string? Environment { get; set; }

    /// <summary>The Paddle product (<c>pro_…</c>).</summary>
    public string? ProductId { get; set; }

    /// <summary>Plan id to Paddle price (<c>pri_…</c>): exactly the paid plans. Free has no Paddle price.</summary>
    public Dictionary<string, string> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The server-side sandbox API key (<c>pdl_sdbx_apikey_…</c>). Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The webhook destination's secret key (<c>pdl_ntfset_…</c>), used to verify the <c>Paddle-Signature</c> of every webhook. Secret.</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>The client-side token for Paddle.js (<c>test_…</c> in the sandbox). Not a server secret, but kept out of source like one.</summary>
    public string? ClientToken { get; set; }

    /// <summary>How far a webhook's signature time may be from now (seconds). A replay within it is recognised by its event id and changes nothing.</summary>
    public int WebhookToleranceSeconds { get; set; } = 300;

    /// <summary>How often the reconciliation reads back from Paddle what missed webhooks may have left behind (minutes; 0: never, e.g. in tests).</summary>
    public int ReconcileMinutes { get; set; } = 15;

    /// <summary>All three credentials are set: the Paddle provider is used (outside Production).</summary>
    public bool HasCredentials => !string.IsNullOrEmpty(ApiKey) && !string.IsNullOrEmpty(WebhookSecret) && !string.IsNullOrEmpty(ClientToken);

    public bool IsConfigured =>
        Environment is not null || ProductId is not null || Prices.Count > 0 || ApiKey is not null || WebhookSecret is not null || ClientToken is not null;

    /// <summary>Why the section cannot be used, or null when it is absent or valid.</summary>
    public string? Problem(bool production = false)
    {
        if (!IsConfigured) return null;
        if (production) return $"{SectionName} must not be set in the Production environment: only the Paddle sandbox is integrated.";
        if (Environment != Sandbox) return $"{SectionName}:Environment must be \"{Sandbox}\": only the Paddle sandbox may be configured.";
        if (ProductId is null || !ProductIdPattern().IsMatch(ProductId)) return $"{SectionName}:ProductId must be a Paddle product id (pro_…).";
        var paid = PlanCatalog.All.Where(p => p.Paid).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!paid.SetEquals(Prices.Keys)) return $"{SectionName}:Prices must name exactly the paid plans ({string.Join(", ", paid)}).";
        if (Prices.Values.Any(id => !PriceIdPattern().IsMatch(id))) return $"{SectionName}:Prices values must be Paddle price ids (pri_…).";
        if (Prices.Values.Distinct(StringComparer.Ordinal).Count() != Prices.Count) return $"{SectionName}:Prices must give every plan its own price.";
        if (ApiKey is not null && !ApiKey.StartsWith("pdl_sdbx_apikey_", StringComparison.Ordinal))
            return $"{SectionName}:ApiKey must be a Paddle SANDBOX API key (pdl_sdbx_apikey_…); a Live key is never accepted.";
        if (ClientToken is not null && !ClientToken.StartsWith("test_", StringComparison.Ordinal))
            return $"{SectionName}:ClientToken must be a Paddle SANDBOX client-side token (test_…); a Live token is never accepted.";
        if (WebhookSecret is not null && !WebhookSecret.StartsWith("pdl_ntfset_", StringComparison.Ordinal))
            return $"{SectionName}:WebhookSecret must be a Paddle notification destination secret (pdl_ntfset_…).";
        var credentials = new[] { ApiKey, WebhookSecret, ClientToken }.Count(c => !string.IsNullOrEmpty(c));
        if (credentials is > 0 and < 3) return $"{SectionName}: ApiKey, WebhookSecret and ClientToken are set together (all three, or none).";
        if (WebhookToleranceSeconds is < 5 or > 3600) return $"{SectionName}:WebhookToleranceSeconds must be between 5 and 3600.";
        if (ReconcileMinutes is < 0 or > 1440) return $"{SectionName}:ReconcileMinutes must be between 0 (off) and 1440.";
        return null;
    }

    /// <summary>The plan a Paddle price bills, or null for a price that is not one of ours.</summary>
    public string? PlanForPrice(string? priceId) =>
        priceId is null ? null : Prices.FirstOrDefault(p => string.Equals(p.Value, priceId, StringComparison.Ordinal)).Key;

    [GeneratedRegex("^pro_[a-z0-9]{26}$")]
    private static partial Regex ProductIdPattern();

    [GeneratedRegex("^pri_[a-z0-9]{26}$")]
    private static partial Regex PriceIdPattern();
}
