using Awid.Gateway;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary><c>Gateway:Registry</c>: off by default, bounded, and refused at startup (naming the setting) when wrong. Holds no secret by design.</summary>
public sealed class RegistryOptionsTests
{
    private const string Subscription = "11111111-2222-3333-4444-555555555555";
    private const string Identity = "66666666-7777-8888-9999-000000000000";

    private static RegistryOptions Valid() => new()
    {
        Enabled = true,
        SubscriptionId = Subscription,
        ResourceGroup = "awid-registry-rg",
        RegistryName = "awiddeploy",
        LoginServer = "awiddeploy.azurecr.io",
        ManagedIdentityClientId = Identity,
    };

    private static Dictionary<string, string?> Enabled(params (string Key, string? Value)[] overrides)
    {
        var s = new Dictionary<string, string?>
        {
            ["Gateway:Registry:Enabled"] = "true",
            ["Gateway:Registry:SubscriptionId"] = Subscription,
            ["Gateway:Registry:ResourceGroup"] = "awid-registry-rg",
            ["Gateway:Registry:RegistryName"] = "awiddeploy",
            ["Gateway:Registry:LoginServer"] = "awiddeploy.azurecr.io",
            ["Gateway:Registry:ManagedIdentityClientId"] = Identity,
        };
        foreach (var (key, value) in overrides) s[$"Gateway:Registry:{key}"] = value;
        return s;
    }

    [Fact]
    public void The_defaults_are_off_and_are_the_approved_values_and_pass_validation()
    {
        var options = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build().GetSection("Gateway").Get<GatewayOptions>() ?? new GatewayOptions();
        var r = options.Registry;

        Assert.False(r.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(30), r.CredentialLifetime);
        Assert.Equal(6, r.IssuancesPerUserPerHour);
        Assert.Equal(60, r.MaxLiveCredentials);
        Assert.Equal(TimeSpan.FromMinutes(2), r.PendingTimeout);
        Assert.Equal(TimeSpan.FromMinutes(2), r.ExpiryGrace);
        Assert.Equal(TimeSpan.FromSeconds(30), r.JanitorInterval);
        Assert.Equal(TimeSpan.FromMinutes(15), r.ReconcileInterval);
        Assert.False(r.RemoveUnknownResources);
        Assert.Equal(TimeSpan.FromSeconds(45), r.IssueDeadline);
        Assert.Null(RegistryOptionsValidator.Check(r));   // off with no Azure coordinates is valid
    }

    [Fact]
    public void A_complete_enabled_configuration_passes()
    {
        Assert.Null(RegistryOptionsValidator.Check(Valid()));
    }

    [Theory]
    [InlineData("SubscriptionId", "", "SubscriptionId")]
    [InlineData("SubscriptionId", "not-a-guid", "SubscriptionId")]
    [InlineData("SubscriptionId", "00000000-0000-0000-0000-000000000000", "SubscriptionId")]
    [InlineData("ResourceGroup", "", "ResourceGroup")]
    [InlineData("ResourceGroup", "bad group", "ResourceGroup")]
    [InlineData("ResourceGroup", "ends-with-dot.", "ResourceGroup")]
    [InlineData("RegistryName", "abcd", "RegistryName")]
    [InlineData("RegistryName", "has-hyphen", "RegistryName")]
    [InlineData("LoginServer", "", "LoginServer")]
    [InlineData("LoginServer", "https://awiddeploy.azurecr.io", "LoginServer")]
    [InlineData("LoginServer", "awiddeploy.azurecr.io:443", "LoginServer")]
    [InlineData("LoginServer", "AWIDDEPLOY.azurecr.io", "LoginServer")]
    [InlineData("LoginServer", "awiddeploy.example.com", "LoginServer")]
    [InlineData("ManagedIdentityClientId", "", "ManagedIdentityClientId")]
    [InlineData("ManagedIdentityClientId", "zzzz", "ManagedIdentityClientId")]
    public void An_enabled_registry_needs_valid_azure_coordinates(string setting, string value, string named)
    {
        var r = Valid();
        typeof(RegistryOptions).GetProperty(setting)!.SetValue(r, value);

        var problem = RegistryOptionsValidator.Check(r);

        Assert.NotNull(problem);
        Assert.Contains($"Gateway:Registry:{named}", problem);
        if (value.Length > 3) Assert.DoesNotContain(value, problem, StringComparison.Ordinal);   // a bad value is never echoed
    }

    [Fact]
    public void A_disabled_registry_does_not_need_the_azure_coordinates_but_its_bounds_still_apply()
    {
        var r = new RegistryOptions { Enabled = false, SubscriptionId = "garbage", LoginServer = "garbage" };
        Assert.Null(RegistryOptionsValidator.Check(r));

        r.IssuancesPerUserPerHour = 0;
        Assert.Contains("IssuancesPerUserPerHour", RegistryOptionsValidator.Check(r));
    }

    [Theory]
    [InlineData("CredentialLifetime", "00:04:59", "CredentialLifetime")]
    [InlineData("CredentialLifetime", "02:00:01", "CredentialLifetime")]
    [InlineData("IssuancesPerUserPerHour", "0", "IssuancesPerUserPerHour")]
    [InlineData("IssuancesPerUserPerHour", "61", "IssuancesPerUserPerHour")]
    [InlineData("MaxLiveCredentials", "0", "MaxLiveCredentials")]
    [InlineData("MaxLiveCredentials", "91", "MaxLiveCredentials")]
    [InlineData("PendingTimeout", "00:00:29", "PendingTimeout")]
    [InlineData("PendingTimeout", "00:10:01", "PendingTimeout")]
    [InlineData("ExpiryGrace", "-00:00:01", "ExpiryGrace")]
    [InlineData("ExpiryGrace", "00:10:01", "ExpiryGrace")]
    [InlineData("JanitorInterval", "00:00:04", "JanitorInterval")]
    [InlineData("JanitorInterval", "00:10:01", "JanitorInterval")]
    [InlineData("ReconcileInterval", "00:00:59", "ReconcileInterval")]
    [InlineData("ReconcileInterval", "06:00:01", "ReconcileInterval")]
    [InlineData("IssueDeadline", "00:00:09", "IssueDeadline")]
    [InlineData("IssueDeadline", "00:02:01", "IssueDeadline")]
    public void Every_numeric_setting_is_bounded(string setting, string value, string named)
    {
        var r = Valid();
        var property = typeof(RegistryOptions).GetProperty(setting)!;
        property.SetValue(r, property.PropertyType == typeof(int) ? int.Parse(value) : TimeSpan.Parse(value));

        Assert.Contains($"Gateway:Registry:{named}", RegistryOptionsValidator.Check(r));
    }

    [Fact]
    public void The_bounds_include_their_edges()
    {
        var r = Valid();
        r.CredentialLifetime = TimeSpan.FromMinutes(5);
        r.IssuancesPerUserPerHour = 60;
        r.MaxLiveCredentials = 90;
        r.ExpiryGrace = TimeSpan.Zero;
        r.JanitorInterval = TimeSpan.FromSeconds(5);
        r.ReconcileInterval = TimeSpan.FromMinutes(1);
        r.IssueDeadline = TimeSpan.FromSeconds(10);
        r.PendingTimeout = TimeSpan.FromSeconds(30);
        Assert.Null(RegistryOptionsValidator.Check(r));

        r.CredentialLifetime = TimeSpan.FromMinutes(120);
        r.PendingTimeout = TimeSpan.FromMinutes(10);
        r.IssueDeadline = TimeSpan.FromSeconds(120);
        r.ReconcileInterval = TimeSpan.FromHours(6);
        Assert.Null(RegistryOptionsValidator.Check(r));
    }

    [Fact]
    public void A_pending_timeout_that_would_abandon_a_running_issuance_is_refused()
    {
        var r = Valid();
        r.IssueDeadline = TimeSpan.FromSeconds(60);
        r.PendingTimeout = TimeSpan.FromSeconds(60);

        Assert.Contains("PendingTimeout must be longer than", RegistryOptionsValidator.Check(r));
    }

    [Fact]
    public async Task The_gateway_starts_with_the_registry_off_and_with_a_complete_enabled_configuration()
    {
        await using (await GatewayHost.StartAsync(TestTokens.GatewaySettings())) { }
        await using (await GatewayHost.StartAsync(TestTokens.GatewaySettings(Enabled()))) { }
    }

    [Theory]
    [InlineData("LoginServer", "not a host", "Gateway:Registry:LoginServer")]
    [InlineData("IssuancesPerUserPerHour", "0", "Gateway:Registry:IssuancesPerUserPerHour")]
    [InlineData("ManagedIdentityClientId", "", "Gateway:Registry:ManagedIdentityClientId")]
    public async Task The_gateway_refuses_to_start_on_a_bad_registry_setting_and_names_it(string key, string value, string expected)
    {
        var e = await Assert.ThrowsAsync<OptionsValidationException>(() => GatewayHost.StartAsync(TestTokens.GatewaySettings(Enabled((key, value)))));

        Assert.Contains(expected, e.Message);
    }
}
