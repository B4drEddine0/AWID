using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Awid.Cli.Deploy;
using Awid.Gateway;
using Awid.Gateway.Registry;
using Awid.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary>
/// Pins of the registry credential feature's configuration and documentation: it is OFF by default in every file an operator copies from, nothing in the Compose file or the
/// environment templates is a secret, the Deploy VM's files carry no registry setting, the compose defaults equal the code's, and the runbook and the other documents say
/// what the code does. These are repository-file checks; the behavior behind them is tested where it lives.
/// </summary>
public sealed class RegistryConfigPinTests
{
    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static string Read(string relativePath) => File.ReadAllText(RepoFile(relativePath)).Replace("\r\n", "\n");

    /// <summary>The Gateway service's environment lines in deploy/docker-compose.yml.</summary>
    private static string GatewayService()
    {
        var lines = Read("deploy/docker-compose.yml").Split('\n');
        var start = Array.FindIndex(lines, l => l == "  gateway:");
        Assert.True(start >= 0);
        var end = Array.FindIndex(lines, start + 1, l => l.Length > 0 && !l.StartsWith("   ", StringComparison.Ordinal));
        return string.Join('\n', lines[start..end]);
    }

    /// <summary>Setting name (e.g. <c>Enabled</c>) → (variable, default) for every <c>Gateway__Registry__*</c> line in the Gateway's environment.</summary>
    private static Dictionary<string, (string Variable, string Default)> ComposeRegistrySettings()
    {
        var result = new Dictionary<string, (string, string)>();
        foreach (Match m in Regex.Matches(GatewayService(), @"(?m)^\s+Gateway__Registry__(\w+): \$\{(REGISTRY_[A-Z_]+):-([^}]*)\}\s*$"))
            result[m.Groups[1].Value] = (m.Groups[2].Value, m.Groups[3].Value);
        return result;
    }

    /// <summary>The settings deliberately not exposed through the environment (fixed approved values; see the runbook).</summary>
    private static readonly string[] NotExposed = ["PendingTimeout", "ExpiryGrace", "JanitorInterval", "ReconcileInterval", "IssueDeadline", "MaxLayerBytes", "UserFacingHost"];

    // ---- code defaults ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_codes_own_defaults_are_off_conservative_and_valid()
    {
        var defaults = new RegistryOptions();

        Assert.False(defaults.Enabled);
        Assert.False(defaults.RemoveUnknownResources);            // never deletes resources it cannot account for, unless told to
        Assert.Equal(TimeSpan.FromMinutes(30), defaults.CredentialLifetime);
        Assert.Equal(6, defaults.IssuancesPerUserPerHour);
        Assert.Equal(60, defaults.MaxLiveCredentials);
        Assert.True(defaults.MaxLiveCredentials <= 90, "headroom below a Basic registry's 100 tokens and 100 scope maps");
        Assert.True(defaults.IssueDeadline < defaults.PendingTimeout, "the janitor must not abandon an issuance that may still finish");
        Assert.Equal("", defaults.SubscriptionId + defaults.ResourceGroup + defaults.RegistryName + defaults.LoginServer + defaults.ManagedIdentityClientId);   // no coordinates baked in
        Assert.Null(RegistryOptionsValidator.Check(defaults));
        Assert.True(new RegistryJanitorOptions().Run, "the janitor runs whenever the registry is on: it is the registry's switch that is off, not the janitor's");
    }

    [Fact]
    public void Azure_addresses_and_timings_are_code_not_configuration()
    {
        // A setting that could repoint ARM or IMDS would let anyone who can edit the environment send the managed identity's token anywhere.
        var configurable = typeof(RegistryOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name);

        Assert.DoesNotContain(configurable, name => Regex.IsMatch(name, "Imds|ArmBase|Endpoint|Authority|Uri|Url", RegexOptions.IgnoreCase));
        Assert.Equal(new Uri("http://169.254.169.254"), new RegistryAzureEndpoints().ImdsBase);
        Assert.Equal(new Uri("https://management.azure.com"), new RegistryAzureEndpoints().ArmBase);
        Assert.Equal("2025-04-01", RegistryAzureEndpoints.ArmApiVersion);
    }

    // ---- docker-compose.yml ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Compose_passes_every_exposed_registry_setting_from_a_registry_variable_and_nothing_else()
    {
        var composeSettings = ComposeRegistrySettings();
        var codeSettings = typeof(RegistryOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).ToHashSet();

        Assert.Equal(codeSettings.Except(NotExposed).Order(), composeSettings.Keys.Order());         // every exposed setting, and no invented one
        var expected = new Dictionary<string, string>
        {
            ["Enabled"] = "REGISTRY_ENABLED", ["SubscriptionId"] = "REGISTRY_SUBSCRIPTION_ID", ["ResourceGroup"] = "REGISTRY_RESOURCE_GROUP", ["RegistryName"] = "REGISTRY_NAME",
            ["LoginServer"] = "REGISTRY_LOGIN_SERVER", ["PublicHost"] = "REGISTRY_PUBLIC_HOST", ["ManagedIdentityClientId"] = "REGISTRY_MANAGED_IDENTITY_CLIENT_ID", ["CredentialLifetime"] = "REGISTRY_CREDENTIAL_LIFETIME",
            ["IssuancesPerUserPerHour"] = "REGISTRY_ISSUANCES_PER_USER_PER_HOUR", ["MaxLiveCredentials"] = "REGISTRY_MAX_LIVE_CREDENTIALS", ["RemoveUnknownResources"] = "REGISTRY_REMOVE_UNKNOWN_RESOURCES",
        };
        Assert.Equal(expected.OrderBy(p => p.Key), composeSettings.Select(p => KeyValuePair.Create(p.Key, p.Value.Variable)).OrderBy(p => p.Key));
    }

    [Fact]
    public void Compose_has_the_registry_switched_off_and_the_numeric_defaults_equal_the_codes()
    {
        var settings = ComposeRegistrySettings();
        var defaults = new RegistryOptions();

        Assert.Equal("false", settings["Enabled"].Default);                                       // off unless deploy/.env says otherwise
        Assert.Equal("false", settings["RemoveUnknownResources"].Default);
        Assert.Equal(defaults.CredentialLifetime, TimeSpan.Parse(settings["CredentialLifetime"].Default));
        Assert.Equal(defaults.IssuancesPerUserPerHour, int.Parse(settings["IssuancesPerUserPerHour"].Default));
        Assert.Equal(defaults.MaxLiveCredentials, int.Parse(settings["MaxLiveCredentials"].Default));
        foreach (var coordinate in new[] { "SubscriptionId", "ResourceGroup", "RegistryName", "LoginServer", "ManagedIdentityClientId" })
            Assert.Equal("", settings[coordinate].Default);                                       // nothing baked into the file
    }

    [Fact]
    public void No_registry_variable_is_a_secret_and_compose_names_no_azure_credential_for_the_gateway()
    {
        var gateway = GatewayService();

        foreach (var (_, (variable, _)) in ComposeRegistrySettings())
            Assert.DoesNotMatch("(?i)SECRET|PASSWORD|KEY|TOKEN|CONNECTION|CERT", variable);
        Assert.DoesNotMatch(@"(?im)^\s+(AZURE_CLIENT_SECRET|AZURE_CLIENT_CERTIFICATE|AZURE_TENANT_ID|AZURE_CLIENT_ID|IDENTITY_ENDPOINT|IDENTITY_HEADER|IMDS_ENDPOINT)\b", gateway);   // the identity is the VM's, not a credential in the environment
    }

    [Fact]
    public async Task The_gateway_starts_with_exactly_what_compose_gives_it_by_default_and_the_registry_is_off()
    {
        // What the container sees when deploy/.env sets none of the REGISTRY_* variables: the compose defaults, as strings, through the real configuration binder.
        var settings = ComposeRegistrySettings().ToDictionary(p => $"Gateway:Registry:{p.Key}", p => (string?)p.Value.Default);

        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(settings));

        var bound = gateway.Services.GetRequiredService<IOptions<GatewayOptions>>().Value.Registry;
        Assert.False(bound.Enabled);
        Assert.Equal(new RegistryOptions().CredentialLifetime, bound.CredentialLifetime);
        Assert.Equal(new RegistryOptions().IssuancesPerUserPerHour, bound.IssuancesPerUserPerHour);
        Assert.Equal(new RegistryOptions().MaxLiveCredentials, bound.MaxLiveCredentials);
        Assert.False(bound.RemoveUnknownResources);
    }

    // ---- environment templates --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("deploy/.env.example")]
    [InlineData("deploy/.env.staging.example")]
    public void Environment_templates_document_every_registry_variable_commented_out_and_never_turn_it_on(string file)
    {
        var text = Read(file);

        foreach (var (_, (variable, _)) in ComposeRegistrySettings())
            Assert.Matches($@"(?m)^# {variable}=", text);                                         // documented...
        Assert.DoesNotMatch(@"(?m)^\s*REGISTRY_[A-Z_]+=", text);                                  // ...and not active: copying the template changes nothing
        Assert.DoesNotMatch(@"(?m)^\s*#?\s*REGISTRY_ENABLED=\s*true", text);                      // not even as a commented-out suggestion
        Assert.DoesNotMatch(@"(?m)^\s*#?\s*REGISTRY_REMOVE_UNKNOWN_RESOURCES=\s*true", text);
        Assert.Matches(@"(?m)^# REGISTRY_ENABLED=false\b", text);
        Assert.DoesNotMatch(@"(?m)^#? ?REGISTRY_(SUBSCRIPTION_ID|MANAGED_IDENTITY_CLIENT_ID)=\s*[0-9a-fA-F]{8}-", text);   // no real-looking id
    }

    [Fact]
    public void The_deploy_vm_carries_no_registry_management_setting_and_no_push_credential()
    {
        foreach (var file in Directory.EnumerateFiles(RepoFile("deploy-vm"), "*", SearchOption.TopDirectoryOnly))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("REGISTRY_ENABLED", text);
            Assert.DoesNotContain("Gateway__Registry", text);
            Assert.DoesNotContain("registries/tokens/write", text);                                   // the issuer role's actions belong to the Tunnel VM's identity, never here
            Assert.DoesNotContain("awid-registry-issuer", text);
        }
    }

    // ---- documentation ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_runbook_exists_and_covers_pause_revoke_all_the_janitor_recovery_and_safe_shutdown()
    {
        var doc = Read("docs/registry-operations.md");

        foreach (var heading in new[] { "## 4. Turning it on", "## 5. Operator controls", "## 6. The janitor", "## 7. Recovery, shutdown and disabling", "## 8. Monitoring and storage-abuse safeguards", "## 9. Staging drills" })
            Assert.Contains(heading, doc);
        Assert.Contains("**The feature is off by default**", doc);
        Assert.Contains("api/operator/registry/pause", doc);
        Assert.Contains("api/operator/registry/resume", doc);
        Assert.Contains("api/operator/registry/revoke-all", doc);
        Assert.Contains("Switching the feature off safely", doc);
        Assert.Contains("FOR UPDATE SKIP LOCKED", doc);
        Assert.Contains("stops after three consecutive failures", doc);
        Assert.Contains("rbac-abac", doc);                                                        // the role-assignment-mode prerequisite
        Assert.Contains("deploy/imds-isolation", doc);                                            // the IMDS prerequisite
    }

    [Fact]
    public void The_runbook_documents_every_configuration_variable_every_metric_and_every_audit_event()
    {
        var doc = Read("docs/registry-operations.md");

        foreach (var (_, (variable, _)) in ComposeRegistrySettings()) Assert.Contains(variable, doc);
        foreach (Match m in Regex.Matches(Read("Awid.Gateway/Registry/RegistryMetrics.cs"), "\"(awid\\.registry\\.[a-z_.]+)\"")) Assert.Contains(m.Groups[1].Value, doc);
        foreach (Match m in Regex.Matches(Read("Awid.ControlPlane/Services/AuditLog.cs"), "\"(registry\\.[a-z_]+)\"")) Assert.Contains(m.Groups[1].Value, doc);
        foreach (var code in new[] { "REGISTRY_PAUSED", "REGISTRY_CAPACITY", "REGISTRY_UNAVAILABLE", "REGISTRY_ERROR", "REGISTRY_CREDENTIAL_ACTIVE", "REGISTRY_RATE_LIMITED" }) Assert.Contains(code, doc);
    }

    [Fact]
    public void No_registry_document_contains_a_real_looking_secret()
    {
        foreach (var file in new[] { "docs/registry-operations.md", "docs/deployment.md", "docs/deploy-production-readiness.md", "deploy/.env.example", "deploy/.env.staging.example" })
        {
            var text = Read(file);
            Assert.DoesNotMatch(@"eyJ[A-Za-z0-9_-]{20,}\.", text);                                                    // a JWT
            Assert.DoesNotMatch(@"(?i)(password|secret|token)\s*[:=]\s*[""']?[A-Za-z0-9+/_-]{24,}", text.Replace("openssl rand -hex 32", ""));
            Assert.DoesNotMatch(@"\b[0-9a-f]{64}\b", text);                                                            // a digest or key
        }
    }

    [Fact]
    public void The_other_documents_say_what_changed()
    {
        var deployment = Read("docs/deployment.md");
        Assert.Contains("### AWID Deploy registry credentials (optional)", deployment);
        Assert.Contains("`REGISTRY_ENABLED` unset or `false`", deployment);
        Assert.Contains("answer 404", deployment);
        Assert.Contains("Gateway__Registry__Enabled", deployment);
        Assert.Contains("run `$C run --rm migrate`", deployment);                                                  // migrate before enabling
        Assert.Contains("read-only \"Push your image\" card", deployment);                                          // the dashboard

        Assert.Contains("Superseded for push authentication", Read("docs/deploy-architecture.md"));
        Assert.Contains("This VM only PULLS", Read("docs/deploy-vm-setup.md"));
        var readiness = Read("docs/deploy-production-readiness.md");
        Assert.Contains("Gates before `REGISTRY_ENABLED=true` in production", readiness);
        Assert.Contains("off by default", readiness);
        Assert.Contains("registry-operations.md", Read("README.md"));
    }

    [Fact]
    public void The_cli_help_describes_the_registry_commands_and_the_isolated_credential()
    {
        var help = DeployCommand.HelpText;

        Assert.Contains("awid deploy registry status", help);
        Assert.Contains("awid deploy registry revoke", help);
        Assert.Contains("short-lived registry credential", help);
        Assert.Contains("temporary Docker configuration", help);
        Assert.Contains("are not touched", help);
    }

    [Fact]
    public void The_dashboards_api_client_has_exactly_one_registry_request_and_it_is_a_read()
    {
        var api = Read("dashboard/src/api.ts");

        Assert.Single(Regex.Matches(api, @"request<[^>]*>\(""[A-Z]+"", ""/registry"));                              // one request to /registry at all
        Assert.Matches(@"request<RegistryStatus>\(""GET"", ""/registry""\)", api);
        Assert.DoesNotMatch(@"""(POST|PUT|PATCH|DELETE)"",\s*[`""]/registry", api);
        // The card's code (not its comments, which explain why it never touches one) never mentions a password, and makes no request of its own.
        var card = Regex.Replace(Read("dashboard/src/components/RegistryCard.tsx"), @"/\*[\s\S]*?\*/", "");
        Assert.DoesNotMatch(@"(?i)password", card.Replace("never issues, shows or revokes a credential", ""));
        Assert.DoesNotMatch(@"fetch\(|api\.", card);
    }
}
