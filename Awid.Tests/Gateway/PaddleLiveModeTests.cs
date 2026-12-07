using System.Text.Json;
using Awid.ControlPlane;
using Awid.Gateway;
using Awid.Gateway.Billing;
using Awid.Gateway.Billing.Paddle;
using Awid.Gateway.ControlPlane;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary>
/// The LIVE Paddle environment: how it is configured, where it is allowed, and that it can never be reached by accident. Everything here uses obviously fake credentials and identifiers
/// and a fake Paddle API; nothing talks to Paddle and nothing can charge anyone.
/// </summary>
public sealed class PaddleLiveModeTests
{
    private const string LiveKey = "pdl_live_apikey_FAKE_TEST_VALUE_NOT_A_KEY";
    private const string LiveToken = "live_FAKE_TEST_VALUE_NOT_A_TOKEN";
    private const string SandboxKey = "pdl_sdbx_apikey_FAKE_TEST_VALUE_NOT_A_KEY";
    private const string SandboxToken = "test_FAKE_TEST_VALUE_NOT_A_TOKEN";
    private const string WebhookSecret = "pdl_ntfset_FAKE_TEST_VALUE_NOT_A_SECRET";
    private const string Domain = "tunnel.example.test";

    private static string Id(string prefix, string tag) => $"{prefix}_{tag.PadRight(26, '0')}";

    internal static PaddleCatalogOptions Live() => new()
    {
        Environment = "production", LiveDomain = Domain, ProductId = Id("pro", "1live"),
        Prices = new(StringComparer.OrdinalIgnoreCase)
        {
            ["starter"] = Id("pri", "1livestarter"), ["pro"] = Id("pri", "1livepro"), ["business"] = Id("pri", "1livebusiness"),
        },
        ApiKey = LiveKey, WebhookSecret = WebhookSecret, ClientToken = LiveToken,
    };

    internal static PaddleCatalogOptions Sandbox() => new()
    {
        Environment = "sandbox", ProductId = Id("pro", "1sandbox"),
        Prices = new(StringComparer.OrdinalIgnoreCase)
        {
            ["starter"] = Id("pri", "1sandboxstarter"), ["pro"] = Id("pri", "1sandboxpro"), ["business"] = Id("pri", "1sandboxbusiness"),
        },
        ApiKey = SandboxKey, WebhookSecret = WebhookSecret, ClientToken = SandboxToken,
    };

    [Fact]
    public void A_live_section_is_valid_only_in_the_production_environment_and_the_sandbox_everywhere_but_there()
    {
        Assert.Null(Live().Problem(production: true, publicDomain: Domain));
        Assert.Contains("only in the Production environment", Live().Problem(production: false));   // development, tests and staging can never use live
        Assert.Contains("must be \"production\"", Sandbox().Problem(production: true, publicDomain: Domain));              // a sandbox provider in Production would let anyone "pay" with a test card
        Assert.Null(Sandbox().Problem(production: false));
    }

    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Awid.slnx"))) root = Path.GetDirectoryName(root)!;
        return root;
    }

    [Fact]
    public void The_production_compose_file_passes_every_paddle_setting_through_with_a_blank_default_so_nothing_is_enabled_unless_configured()
    {
        var compose = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "docker-compose.yml")).Replace("\r\n", "\n");
        var lines = compose.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Billing__Paddle__", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[]
        {
            "Billing__Paddle__ApiKey", "Billing__Paddle__ClientToken", "Billing__Paddle__Environment", "Billing__Paddle__LiveDomain", "Billing__Paddle__Prices__business",
            "Billing__Paddle__Prices__pro", "Billing__Paddle__Prices__starter", "Billing__Paddle__ProductId", "Billing__Paddle__WebhookSecret",
        }, lines.Select(l => l[..l.IndexOf(':')]).Order(StringComparer.Ordinal));
        Assert.All(lines, l => Assert.EndsWith(":-}", l));   // an empty default for each: no value, and above all no live default, is ever baked into the file

        // The example documents each variable but sets none of them.
        var example = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", ".env.example")).Replace("\r\n", "\n").Split('\n');
        foreach (var name in new[] { "PADDLE_ENVIRONMENT", "PADDLE_LIVE_DOMAIN", "PADDLE_PRODUCT_ID", "PADDLE_PRICE_STARTER", "PADDLE_PRICE_PRO", "PADDLE_PRICE_BUSINESS", "PADDLE_API_KEY", "PADDLE_WEBHOOK_SECRET", "PADDLE_CLIENT_TOKEN" })
        {
            Assert.Contains(example, l => l.StartsWith($"# {name}=", StringComparison.Ordinal));
            Assert.DoesNotContain(example, l => l.StartsWith($"{name}=", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_live_section_must_name_the_one_domain_it_runs_on_because_staging_runs_as_Production_too()
    {
        var missing = Live();
        missing.LiveDomain = null;
        Assert.Contains("LiveDomain must equal Gateway:PublicDomain", missing.Problem(production: true, publicDomain: Domain));

        var another = Live();
        another.LiveDomain = "staging.example.test";   // a copied live configuration does nothing on another host
        Assert.Contains("LiveDomain must equal", another.Problem(production: true, publicDomain: Domain));
        Assert.Contains("LiveDomain must equal", Live().Problem(production: true, publicDomain: "staging.example.test"));
        Assert.Contains("LiveDomain must equal", Live().Problem(production: true, publicDomain: null));

        var cased = Live();
        cased.LiveDomain = Domain.ToUpperInvariant();
        Assert.Null(cased.Problem(production: true, publicDomain: Domain));   // host names are case-insensitive

        var sandbox = Sandbox();
        sandbox.LiveDomain = Domain;
        Assert.Contains("applies only with Environment", sandbox.Problem(production: false));
    }

    [Fact]
    public async Task A_live_section_for_another_domain_is_refused_even_in_Production()
    {
        var wrongDomain = Live();
        wrongDomain.LiveDomain = "staging.example.test";
        await using var app = Build("Production", Section(wrongDomain));
        Assert.IsType<NoPaymentProvider>(app.Services.GetRequiredService<IPaymentProvider>());
        Assert.Throws<OptionsValidationException>(() => app.Services.GetRequiredService<IOptions<PaddleCatalogOptions>>().Value);
    }

    [Fact]
    public void Credentials_must_belong_to_the_environment_the_section_names_and_no_message_repeats_them()
    {
        var liveWithSandboxKey = Live();
        liveWithSandboxKey.ApiKey = SandboxKey;
        Assert.Contains("LIVE API key", liveWithSandboxKey.Problem(production: true, publicDomain: Domain));

        var liveWithSandboxToken = Live();
        liveWithSandboxToken.ClientToken = SandboxToken;
        Assert.Contains("LIVE client-side token", liveWithSandboxToken.Problem(production: true, publicDomain: Domain));

        var sandboxWithLiveKey = Sandbox();
        sandboxWithLiveKey.ApiKey = LiveKey;
        Assert.Contains("SANDBOX API key", sandboxWithLiveKey.Problem());

        var sandboxWithLiveToken = Sandbox();
        sandboxWithLiveToken.ClientToken = LiveToken;
        Assert.Contains("SANDBOX client-side token", sandboxWithLiveToken.Problem());

        var notASecret = Live();
        notASecret.WebhookSecret = "whsec_FAKE_TEST_VALUE";
        Assert.Contains("pdl_ntfset_", notASecret.Problem(production: true, publicDomain: Domain));

        foreach (var problem in new[] { liveWithSandboxKey.Problem(true, Domain), liveWithSandboxToken.Problem(true, Domain), sandboxWithLiveKey.Problem(), sandboxWithLiveToken.Problem(), notASecret.Problem(true, Domain) })
            Assert.DoesNotContain("FAKE_TEST_VALUE", problem);
    }

    [Fact]
    public void A_live_section_with_any_credential_missing_is_refused_instead_of_silently_running_without_payments()
    {
        foreach (var drop in new Action<PaddleCatalogOptions>[] { o => o.ApiKey = null, o => o.WebhookSecret = null, o => o.ClientToken = null, o => { o.ApiKey = null; o.WebhookSecret = null; o.ClientToken = null; } })
        {
            var options = Live();
            drop(options);
            Assert.Contains("must all be set", options.Problem(production: true, publicDomain: Domain));
            Assert.False(options.HasCredentials);
        }

        var catalogOnly = Live();
        catalogOnly.ProductId = null;
        Assert.Contains("ProductId", catalogOnly.Problem(production: true, publicDomain: Domain));
    }

    [Fact]
    public void Live_needs_the_reconciliation_that_repairs_a_missed_webhook()
    {
        var off = Live();
        off.ReconcileMinutes = 0;
        Assert.Contains("at least 1", off.Problem(production: true, publicDomain: Domain));

        var sandboxOff = Sandbox();
        sandboxOff.ReconcileMinutes = 0;   // the sandbox and the tests may switch it off
        Assert.Null(sandboxOff.Problem());
    }

    [Fact]
    public void Blank_values_count_as_not_set_because_compose_passes_unset_variables_as_empty_strings()
    {
        var blank = new PaddleCatalogOptions
        {
            Environment = "", LiveDomain = "", ProductId = " ", ApiKey = "", WebhookSecret = "", ClientToken = "  ",
            Prices = new(StringComparer.OrdinalIgnoreCase) { ["starter"] = "", ["pro"] = " ", ["business"] = "" },
        };
        Assert.False(blank.IsConfigured);
        Assert.False(blank.HasCredentials);
        Assert.Null(blank.Problem(production: true, publicDomain: Domain));
        Assert.Null(blank.Problem(production: false));

        var partial = Live();
        partial.Prices["business"] = "";
        Assert.Contains("exactly the paid plans", partial.Problem(production: true, publicDomain: Domain));
    }

    [Fact]
    public void The_API_host_and_the_browser_environment_follow_the_configured_environment()
    {
        Assert.Equal(("https://api.paddle.com", "production", true), (Live().ApiBaseUrl, Live().EnvironmentName, Live().IsLive));
        Assert.Equal(("https://sandbox-api.paddle.com", "sandbox", false), (Sandbox().ApiBaseUrl, Sandbox().EnvironmentName, Sandbox().IsLive));
        Assert.Equal(PaddleCatalogOptions.Sandbox, new PaddleCatalogOptions().EnvironmentName);   // nothing configured is never live
    }

    [Fact]
    public void Each_checkout_policy_allows_the_hosts_of_its_own_environment_and_none_of_the_other()
    {
        var live = GatewayApplication.PaddleLiveCheckoutCsp;
        var sandbox = GatewayApplication.PaddleCheckoutCsp;

        foreach (var host in new[] { "https://cdn.paddle.com", "https://api.paddle.com", "https://buy.paddle.com" }) Assert.Contains(host, live);
        Assert.DoesNotContain("sandbox", live);

        foreach (var host in new[] { "https://sandbox-cdn.paddle.com", "https://sandbox-api.paddle.com", "https://sandbox-buy.paddle.com" }) Assert.Contains(host, sandbox);
        Assert.DoesNotContain("https://api.paddle.com", sandbox);
        Assert.DoesNotContain("https://buy.paddle.com", sandbox);

        foreach (var policy in new[] { live, sandbox })
        {
            Assert.Contains("frame-ancestors 'none'", policy);
            Assert.Contains("object-src 'none'", policy);
            Assert.DoesNotContain("unsafe-eval", policy);
            Assert.DoesNotContain("script-src 'self' 'unsafe-inline'", policy);   // only STYLES may be inline, for Paddle.js
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_provider_talks_only_to_the_API_of_its_own_environment_with_its_own_key_and_prices(bool live)
    {
        var options = live ? Live() : Sandbox();
        var fake = new PaddleProviderTests.FakePaddle();
        var services = new ServiceCollection();
        services.AddHttpClient(PaddleApi.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => fake);
        var clients = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        var catalog = Options.Create(options);
        var provider = new PaddlePaymentProvider(new PaddleApi(clients, catalog), catalog, Options.Create(new ControlPlaneOptions { DashboardUrl = "https://tunnel.example.test" }),
            TimeProvider.System, NullLogger<PaddlePaymentProvider>.Instance);

        var starter = PlanCatalog.Find("starter")!;
        await provider.CreateCheckoutAsync(new CheckoutRequest(Guid.NewGuid(), "dev@example.test", "starter", PlanCatalog.ChargedAmount(starter), PlanCatalog.ChargeCurrency,
            Guid.NewGuid(), Guid.NewGuid(), "https://tunnel.example.test/return", "https://tunnel.example.test/cancel"), CancellationToken.None);

        Assert.NotEmpty(fake.Requests);
        Assert.All(fake.Requests, r => Assert.Equal(live ? "api.paddle.com" : "sandbox-api.paddle.com", r.Host));
        Assert.All(fake.Requests, r => Assert.StartsWith(live ? "Bearer pdl_live_apikey_" : "Bearer pdl_sdbx_apikey_", r.Authorization));
        Assert.Equal(options.Prices["starter"], fake.Bodies("POST", "/transactions").Single()["items"]![0]!["price_id"]!.GetValue<string>());

        var client = JsonSerializer.SerializeToElement(provider.ClientConfiguration);
        Assert.Equal(live ? "production" : "sandbox", client.GetProperty("environment").GetString());
        Assert.Equal(live ? LiveToken : SandboxToken, client.GetProperty("clientToken").GetString());
    }

    // ---- The real application, built (not started) in each hosting environment ----

    private static Microsoft.AspNetCore.Builder.WebApplication Build(string environment, IReadOnlyDictionary<string, string?> paddle)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Gateway:PublicDomain"] = Domain, ["Gateway:PublicScheme"] = "https", ["ControlPlane:DashboardUrl"] = "https://tunnel.example.test",
            ["ConnectionStrings:Awid"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused", ["Email:Enabled"] = "false",
        };
        foreach (var (key, value) in paddle) settings[key] = value;
        return GatewayApplication.Create(["--environment", environment], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(settings);
        });
    }

    private static IReadOnlyDictionary<string, string?> Section(PaddleCatalogOptions o) => new Dictionary<string, string?>
    {
        ["Billing:Paddle:Environment"] = o.Environment, ["Billing:Paddle:LiveDomain"] = o.LiveDomain, ["Billing:Paddle:ProductId"] = o.ProductId,
        ["Billing:Paddle:Prices:starter"] = o.Prices["starter"], ["Billing:Paddle:Prices:pro"] = o.Prices["pro"], ["Billing:Paddle:Prices:business"] = o.Prices["business"],
        ["Billing:Paddle:ApiKey"] = o.ApiKey, ["Billing:Paddle:WebhookSecret"] = o.WebhookSecret, ["Billing:Paddle:ClientToken"] = o.ClientToken,
    };

    [Fact]
    public async Task Live_payments_start_only_for_a_valid_live_section_in_the_Production_environment()
    {
        await using var app = Build("Production", Section(Live()));
        Assert.IsType<PaddlePaymentProvider>(app.Services.GetRequiredService<IPaymentProvider>());
        var options = app.Services.GetRequiredService<IOptions<PaddleCatalogOptions>>().Value;
        Assert.True(options.IsLive);
    }

    [Fact]
    public async Task Nothing_is_enabled_without_configuration_and_blank_pass_through_values_change_nothing()
    {
        await using (var none = Build("Production", new Dictionary<string, string?>()))
        {
            Assert.IsType<NoPaymentProvider>(none.Services.GetRequiredService<IPaymentProvider>());
            Assert.False(none.Services.GetRequiredService<IOptions<PaddleCatalogOptions>>().Value.IsConfigured);
        }

        var blank = new Dictionary<string, string?>
        {
            ["Billing:Paddle:Environment"] = "", ["Billing:Paddle:LiveDomain"] = "", ["Billing:Paddle:ProductId"] = "", ["Billing:Paddle:Prices:starter"] = "", ["Billing:Paddle:Prices:pro"] = "",
            ["Billing:Paddle:Prices:business"] = "", ["Billing:Paddle:ApiKey"] = "", ["Billing:Paddle:WebhookSecret"] = "", ["Billing:Paddle:ClientToken"] = "",
        };
        await using var passedThrough = Build("Production", blank);
        Assert.IsType<NoPaymentProvider>(passedThrough.Services.GetRequiredService<IPaymentProvider>());
        Assert.False(passedThrough.Services.GetRequiredService<IOptions<PaddleCatalogOptions>>().Value.IsConfigured);
    }

    [Theory]
    [InlineData("Production", false)]    // sandbox settings in Production
    [InlineData("Development", true)]    // live settings on a developer's machine
    [InlineData("Testing", true)]        // live settings in tests
    [InlineData("Staging", true)]        // live settings in any environment that is not Production
    public async Task A_mismatched_environment_is_refused_and_never_becomes_a_payment_provider(string hosting, bool liveSection)
    {
        await using var app = Build(hosting, Section(liveSection ? Live() : Sandbox()));
        Assert.IsType<NoPaymentProvider>(app.Services.GetRequiredService<IPaymentProvider>());
        var refused = Assert.Throws<OptionsValidationException>(() => app.Services.GetRequiredService<IOptions<PaddleCatalogOptions>>().Value);
        Assert.DoesNotContain("FAKE_TEST_VALUE", refused.Message);   // the message never repeats a credential
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task The_sandbox_still_works_outside_Production(string hosting)
    {
        await using var app = Build(hosting, Section(Sandbox()));
        Assert.IsType<PaddlePaymentProvider>(app.Services.GetRequiredService<IPaymentProvider>());
        Assert.False(app.Services.GetRequiredService<IOptions<PaddleCatalogOptions>>().Value.IsLive);
    }
}
