using System.Text.RegularExpressions;
using Awid.Gateway.ControlPlane;

namespace Awid.Gateway.Billing;

/// <summary>
/// The Paddle settings (<c>Billing:Paddle</c>): the SANDBOX for development, tests and staging, the LIVE ("production") environment only where the Gateway runs as Production.
/// With all three credentials set and the section valid, the Paddle provider replaces <see cref="NoPaymentProvider"/>; with nothing set there is no provider and nothing changes.
/// <list type="bullet">
///   <item><b>Catalog identifiers</b> (not secrets, but specific to one Paddle environment): <see cref="ProductId"/> and one monthly USD price per paid plan in <see cref="Prices"/>.
///     The sandbox's are in the local development configuration; the live ones are NEVER committed: they are set where the live Gateway is configured (<c>deploy/.env</c>).</item>
///   <item><b>Credentials</b> (secrets, NEVER in a committed file; environment variables or user secrets, e.g. <c>Billing__Paddle__ApiKey</c>): <see cref="ApiKey"/>,
///     <see cref="WebhookSecret"/> and <see cref="ClientToken"/>. They must belong to the environment the section names: a sandbox credential with <c>production</c> or a live one with
///     <c>sandbox</c> stops the Gateway at startup.</item>
/// </list>
/// Fail-closed pairing, so that real payments can never start by accident:
/// <list type="bullet">
///   <item><c>sandbox</c> is accepted everywhere EXCEPT the Production environment (a sandbox provider in production would let anyone "pay" with a test card).</item>
///   <item><c>production</c> (live) is accepted ONLY in the Production environment, with all three live credentials, the product and the prices, AND with <see cref="LiveDomain"/> naming
///     exactly the Gateway's public domain (the stacks do not set an ASP.NET environment, so staging runs as Production too: this second, deliberate opt-in is what keeps live off every
///     host that is not the one named). Development and tests can never use live credentials, and a half-configured live section stops the Gateway instead of silently running without
///     payments.</item>
///   <item>A blank value counts as not set (Compose passes unset variables through as empty strings).</item>
/// </list>
/// The API host follows the environment (<see cref="ApiBaseUrl"/>) and cannot be configured separately. Validation messages never repeat a configured value.
/// </summary>
public sealed partial class PaddleCatalogOptions
{
    public const string SectionName = "Billing:Paddle";
    public const string Sandbox = "sandbox";
    public const string Production = "production";

    /// <summary>The Paddle sandbox API.</summary>
    public const string SandboxApiBaseUrl = "https://sandbox-api.paddle.com";

    /// <summary>The Paddle live API.</summary>
    public const string ProductionApiBaseUrl = "https://api.paddle.com";

    private string? _environment, _productId, _apiKey, _webhookSecret, _clientToken, _liveDomain;

    /// <summary><c>sandbox</c> or <c>production</c> (live) when the section is present.</summary>
    public string? Environment { get => _environment; set => _environment = Blank(value); }

    /// <summary>
    /// The domain real payments may run on: with <c>production</c> it must equal <c>Gateway:PublicDomain</c>, so a copied live configuration does nothing on any other host. Not a secret.
    /// </summary>
    public string? LiveDomain { get => _liveDomain; set => _liveDomain = Blank(value); }

    /// <summary>The Paddle product (<c>pro_…</c>).</summary>
    public string? ProductId { get => _productId; set => _productId = Blank(value); }

    /// <summary>Plan id to Paddle price (<c>pri_…</c>): exactly the paid plans. Free has no Paddle price. Blank entries count as absent (see <see cref="ActivePrices"/>).</summary>
    public Dictionary<string, string> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The server-side API key: <c>pdl_sdbx_apikey_…</c> in the sandbox, <c>pdl_live_apikey_…</c> live. Secret.</summary>
    public string? ApiKey { get => _apiKey; set => _apiKey = Blank(value); }

    /// <summary>The webhook destination's secret key (<c>pdl_ntfset_…</c>), used to verify the <c>Paddle-Signature</c> of every webhook. Secret.</summary>
    public string? WebhookSecret { get => _webhookSecret; set => _webhookSecret = Blank(value); }

    /// <summary>The client-side token for Paddle.js: <c>test_…</c> in the sandbox, <c>live_…</c> live. Not a server secret, but kept out of source like one.</summary>
    public string? ClientToken { get => _clientToken; set => _clientToken = Blank(value); }

    /// <summary>How far a webhook's signature time may be from now (seconds). A replay within it is recognised by its event id and changes nothing.</summary>
    public int WebhookToleranceSeconds { get; set; } = 300;

    /// <summary>How often the reconciliation reads back from Paddle what missed webhooks may have left behind (minutes; 0: never, e.g. in tests; live needs at least 1).</summary>
    public int ReconcileMinutes { get; set; } = 15;

    /// <summary>True for the live environment (<c>production</c>).</summary>
    public bool IsLive => string.Equals(Environment, Production, StringComparison.Ordinal);

    /// <summary>The Paddle API this configuration talks to: the live one only for <c>production</c>, the sandbox otherwise.</summary>
    public string ApiBaseUrl => IsLive ? ProductionApiBaseUrl : SandboxApiBaseUrl;

    /// <summary>The environment name sent to the browser (the value of <see cref="Sandbox"/> or <see cref="Production"/>).</summary>
    public string EnvironmentName => IsLive ? Production : Sandbox;

    /// <summary><see cref="Prices"/> without the blank entries.</summary>
    public IReadOnlyDictionary<string, string> ActivePrices =>
        Prices.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>All three credentials are set: the Paddle provider is used (when the section is valid).</summary>
    public bool HasCredentials => ApiKey is not null && WebhookSecret is not null && ClientToken is not null;

    public bool IsConfigured =>
        Environment is not null || ProductId is not null || ActivePrices.Count > 0 || ApiKey is not null || WebhookSecret is not null || ClientToken is not null || LiveDomain is not null;

    /// <summary>
    /// Why the section cannot be used, or null when it is absent or valid. <paramref name="production"/> says whether the Gateway runs in the Production environment: it decides which
    /// Paddle environment may be named (see the class summary); <paramref name="publicDomain"/> is <c>Gateway:PublicDomain</c>, which <see cref="LiveDomain"/> must equal for live.
    /// </summary>
    public string? Problem(bool production = false, string? publicDomain = null)
    {
        if (!IsConfigured) return null;
        if (Environment is not (Sandbox or Production)) return $"{SectionName}:Environment must be \"{Sandbox}\" or \"{Production}\".";
        if (!IsLive && production)
            return $"{SectionName}:Environment must be \"{Production}\" in the Production environment: a sandbox provider there would let anyone \"pay\" with a test card.";
        if (IsLive && !production)
            return $"{SectionName}:Environment \"{Production}\" (live payments) is allowed only in the Production environment: development, tests and staging use the Paddle sandbox.";
        if (IsLive && (LiveDomain is null || !string.Equals(LiveDomain, publicDomain, StringComparison.OrdinalIgnoreCase)))
            return $"{SectionName}:LiveDomain must equal Gateway:PublicDomain with Environment \"{Production}\": it names the one domain real payments may run on.";
        if (!IsLive && LiveDomain is not null) return $"{SectionName}:LiveDomain applies only with Environment \"{Production}\".";

        if (ProductId is null || !ProductIdPattern().IsMatch(ProductId)) return $"{SectionName}:ProductId must be a Paddle product id (pro_…).";
        var prices = ActivePrices;
        var paid = PlanCatalog.All.Where(p => p.Paid).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!paid.SetEquals(prices.Keys)) return $"{SectionName}:Prices must name exactly the paid plans ({string.Join(", ", paid)}).";
        if (prices.Values.Any(id => !PriceIdPattern().IsMatch(id))) return $"{SectionName}:Prices values must be Paddle price ids (pri_…).";
        if (prices.Values.Distinct(StringComparer.Ordinal).Count() != prices.Count) return $"{SectionName}:Prices must give every plan its own price.";

        var keyPrefix = IsLive ? "pdl_live_apikey_" : "pdl_sdbx_apikey_";
        var tokenPrefix = IsLive ? "live_" : "test_";
        if (ApiKey is not null && !ApiKey.StartsWith(keyPrefix, StringComparison.Ordinal))
            return IsLive
                ? $"{SectionName}:ApiKey must be a Paddle LIVE API key ({keyPrefix}…) with Environment \"{Production}\"; a sandbox key is never accepted there."
                : $"{SectionName}:ApiKey must be a Paddle SANDBOX API key ({keyPrefix}…); a Live key is never accepted.";
        if (ClientToken is not null && !ClientToken.StartsWith(tokenPrefix, StringComparison.Ordinal))
            return IsLive
                ? $"{SectionName}:ClientToken must be a Paddle LIVE client-side token ({tokenPrefix}…) with Environment \"{Production}\"; a sandbox token is never accepted there."
                : $"{SectionName}:ClientToken must be a Paddle SANDBOX client-side token ({tokenPrefix}…); a Live token is never accepted.";
        if (WebhookSecret is not null && !WebhookSecret.StartsWith("pdl_ntfset_", StringComparison.Ordinal))
            return $"{SectionName}:WebhookSecret must be a Paddle notification destination secret (pdl_ntfset_…).";
        var credentials = new[] { ApiKey, WebhookSecret, ClientToken }.Count(c => c is not null);
        if (IsLive && credentials != 3) return $"{SectionName}: with Environment \"{Production}\", ApiKey, WebhookSecret and ClientToken must all be set: a live section without them would run without payments.";
        if (credentials is > 0 and < 3) return $"{SectionName}: ApiKey, WebhookSecret and ClientToken are set together (all three, or none).";
        if (WebhookToleranceSeconds is < 5 or > 3600) return $"{SectionName}:WebhookToleranceSeconds must be between 5 and 3600.";
        if (ReconcileMinutes is < 0 or > 1440) return $"{SectionName}:ReconcileMinutes must be between 0 (off) and 1440.";
        if (IsLive && ReconcileMinutes < 1) return $"{SectionName}:ReconcileMinutes must be at least 1 with Environment \"{Production}\": the reconciliation repairs what a missed webhook leaves behind.";
        return null;
    }

    /// <summary>The plan a Paddle price bills, or null for a price that is not one of ours.</summary>
    public string? PlanForPrice(string? priceId) =>
        priceId is null ? null : ActivePrices.FirstOrDefault(p => string.Equals(p.Value, priceId, StringComparison.Ordinal)).Key;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    [GeneratedRegex("^pro_[a-z0-9]{26}$")]
    private static partial Regex ProductIdPattern();

    [GeneratedRegex("^pri_[a-z0-9]{26}$")]
    private static partial Regex PriceIdPattern();
}
