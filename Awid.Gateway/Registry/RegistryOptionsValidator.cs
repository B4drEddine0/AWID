using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

/// <summary>
/// Startup validation of <c>Gateway:Registry</c>. The numeric bounds are checked even while the feature is off (a typo should not wait for the day it is switched on);
/// the Azure coordinates are required only when it is enabled. Every message names the exact setting that is wrong and never echoes a value that could be a secret.
/// </summary>
public sealed partial class RegistryOptionsValidator : IValidateOptions<GatewayOptions>
{
    public ValidateOptionsResult Validate(string? name, GatewayOptions options)
    {
        var problem = Check(options.Registry) ?? CheckPublicHost(options);
        return problem is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problem);
    }

    /// <summary>The public name must be one label under the gateway's own domain: that is what its certificate covers and what reaches this process.</summary>
    public static string? CheckPublicHost(GatewayOptions o)
    {
        var host = o.Registry.PublicHost;
        if (host.Length == 0) return null;
        return Tunnels.Subdomains.TryExtract(host, o.PublicDomain, out var label) && o.ReservedSubdomains.Contains(label, StringComparer.OrdinalIgnoreCase) && host == host.ToLowerInvariant()
            ? null : "Gateway:Registry:PublicHost must be a lower-case name directly under Gateway:PublicDomain whose first label is in Gateway:ReservedSubdomains (such as registry.example.com).";
    }

    /// <summary>The first problem found, or null.</summary>
    public static string? Check(RegistryOptions r)
    {
        if (r.CredentialLifetime < TimeSpan.FromMinutes(5) || r.CredentialLifetime > TimeSpan.FromMinutes(120))
            return "Gateway:Registry:CredentialLifetime must be between 5 and 120 minutes.";
        if (r.IssuancesPerUserPerHour is < 1 or > 60)
            return "Gateway:Registry:IssuancesPerUserPerHour must be between 1 and 60.";
        if (r.MaxLiveCredentials is < 1 or > 90)
            return "Gateway:Registry:MaxLiveCredentials must be between 1 and 90 (a Basic registry holds 100 tokens and 100 scope maps; the rest is headroom for cleanup).";
        if (r.PendingTimeout < TimeSpan.FromSeconds(30) || r.PendingTimeout > TimeSpan.FromMinutes(10))
            return "Gateway:Registry:PendingTimeout must be between 30 seconds and 10 minutes.";
        if (r.ExpiryGrace < TimeSpan.Zero || r.ExpiryGrace > TimeSpan.FromMinutes(10))
            return "Gateway:Registry:ExpiryGrace must be between 0 and 10 minutes.";
        if (r.JanitorInterval < TimeSpan.FromSeconds(5) || r.JanitorInterval > TimeSpan.FromMinutes(10))
            return "Gateway:Registry:JanitorInterval must be between 5 seconds and 10 minutes.";
        if (r.ReconcileInterval < TimeSpan.FromMinutes(1) || r.ReconcileInterval > TimeSpan.FromHours(6))
            return "Gateway:Registry:ReconcileInterval must be between 1 minute and 6 hours.";
        if (r.IssueDeadline < TimeSpan.FromSeconds(10) || r.IssueDeadline > TimeSpan.FromSeconds(120))
            return "Gateway:Registry:IssueDeadline must be between 10 and 120 seconds.";
        if (r.PendingTimeout <= r.IssueDeadline)
            return "Gateway:Registry:PendingTimeout must be longer than Gateway:Registry:IssueDeadline, or the janitor would abandon issuances that are still allowed to finish.";

        if (!r.Enabled) return null;

        if (!Guid.TryParseExact(r.SubscriptionId, "D", out var subscription) || subscription == Guid.Empty)
            return "Gateway:Registry:SubscriptionId must be the subscription's GUID when the registry is enabled.";
        if (!ResourceGroupName().IsMatch(r.ResourceGroup) || r.ResourceGroup.EndsWith('.'))
            return "Gateway:Registry:ResourceGroup must be a valid Azure resource group name (1-90 letters, digits, '_', '(', ')', '.', '-', not ending in '.') when the registry is enabled.";
        if (!RegistryName().IsMatch(r.RegistryName))
            return "Gateway:Registry:RegistryName must be 5-50 letters and digits when the registry is enabled.";
        if (!LoginServer().IsMatch(r.LoginServer))
            return "Gateway:Registry:LoginServer must be a lower-case host name ending in .azurecr.io, with no scheme, port or path, when the registry is enabled.";
        if (!Guid.TryParseExact(r.ManagedIdentityClientId, "D", out var client) || client == Guid.Empty)
            return "Gateway:Registry:ManagedIdentityClientId must be the managed identity's client id (a GUID) when the registry is enabled.";
        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9_().-]{1,90}$")]
    private static partial Regex ResourceGroupName();

    [GeneratedRegex("^[a-zA-Z0-9]{5,50}$")]
    private static partial Regex RegistryName();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{3,48}[a-z0-9]\.azurecr\.io$")]
    private static partial Regex LoginServer();
}
