namespace Awid.Gateway.Billing;

/// <summary>
/// The version of the Terms and Conditions and the Refund and cancellation policy that a purchase must be accepted under. The server REQUIRES the request to carry exactly this
/// version (see <see cref="BillingService.RequestPlanChangeAsync"/>) and records it, with the server's time, when it takes the acceptance.
/// <para>
/// Bump it whenever the Terms or the Refund policy change in substance (their wording, or the operator details and legal text published in them): every customer is then asked to accept
/// again before their next purchase. The dashboard shows the same value (<c>policyVersion</c> in <c>dashboard/src/site/legal.ts</c>); a test keeps the two identical.
/// </para>
/// </summary>
public static class BillingPolicy
{
    public const string Version = "2026-12-11.2";

    /// <summary>The documents the acceptance covers (stored with every record).</summary>
    public const string Documents = "terms,refund-policy";

    /// <summary>The purchases that need an acceptance: a first paid plan (<c>checkout</c>) and a charged move to a higher paid plan (<c>upgrade</c>). Cancelling, downgrading and withdrawing a scheduled change charge nothing and need none.</summary>
    public const string CheckoutAction = "checkout";
    public const string UpgradeAction = "upgrade";
}
