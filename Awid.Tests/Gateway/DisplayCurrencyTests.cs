using System.Net;
using System.Text.Json;
using Awid.Gateway.Billing;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary>
/// The pricing page's APPROXIMATE dirham amounts: the rate is read on the server, at most once per refresh period, never shown when implausible, kept while recent after a failure,
/// and replaced by the configured fixed approximation (labelled as such) when no recent rate is known. Plans are charged in USD; nothing here charges anyone.
/// </summary>
public sealed class DisplayCurrencyTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private const string Good = """{"result":"success","provider":"https://www.exchangerate-api.com","base_code":"USD","time_last_update_unix":1795996952,"rates":{"USD":1,"MAD":10.040897,"EUR":0.86}}""";

    private sealed class Rates(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;
        public string? LastUri;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri?.ToString();
            return Task.FromResult(answer(Interlocked.Increment(ref Calls)));
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static (ExchangeRateService Service, Rates Handler, ManualClock Clock) Create(Func<int, HttpResponseMessage> answer, DisplayCurrencyOptions? options = null)
    {
        var handler = new Rates(answer);
        var clock = new ManualClock(Start);
        return (new ExchangeRateService(new Clients(handler), Options.Create(options ?? new DisplayCurrencyOptions()), clock, NullLogger<ExchangeRateService>.Instance), handler, clock);
    }

    [Fact]
    public async Task A_live_rate_is_read_once_and_kept_until_the_refresh_period_ends()
    {
        var (rates, handler, clock) = Create(_ => Json(Good));
        var first = await rates.GetAsync(default);
        Assert.Equal(new MadDisplayRate(10.0409m, DateTimeOffset.FromUnixTimeSeconds(1795996952), "ExchangeRate-API", "https://www.exchangerate-api.com", Live: true), first);
        Assert.Equal("https://open.er-api.com/v6/latest/USD", handler.LastUri);

        clock.Advance(TimeSpan.FromHours(11));
        Assert.Equal(first, await rates.GetAsync(default));
        Assert.Equal(1, handler.Calls);   // one read per refresh period, whatever the traffic

        clock.Advance(TimeSpan.FromHours(2));
        await rates.GetAsync(default);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Without_any_rate_the_fixed_approximation_is_shown_and_labelled_and_a_failed_read_is_retried_later()
    {
        var (rates, handler, clock) = Create(_ => Json("{}", HttpStatusCode.ServiceUnavailable), new DisplayCurrencyOptions { FallbackMadPerUsd = 9.9m });
        Assert.Equal(new MadDisplayRate(9.9m, null, "fixed", null, Live: false), await rates.GetAsync(default));
        await rates.GetAsync(default);
        Assert.Equal(1, handler.Calls);   // not hammered while it is down
        clock.Advance(TimeSpan.FromMinutes(29));
        await rates.GetAsync(default);
        Assert.Equal(1, handler.Calls);   // the source blocks a client that calls too often for 20 minutes: retried after 30
        clock.Advance(TimeSpan.FromMinutes(2));
        await rates.GetAsync(default);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("""{"result":"error","error-type":"unsupported-code"}""")]
    [InlineData("""{"result":"success","base_code":"EUR","rates":{"MAD":10.9}}""")]
    [InlineData("""{"result":"success","base_code":"USD","rates":{"EUR":0.86}}""")]
    [InlineData("""{"result":"success","base_code":"USD","rates":{"MAD":0.1}}""")]
    [InlineData("""{"result":"success","base_code":"USD","rates":{"MAD":1004}}""")]
    [InlineData("not json")]
    public async Task An_answer_without_a_plausible_usd_to_mad_rate_is_never_shown(string body)
    {
        var (rates, _, _) = Create(_ => Json(body));
        var shown = await rates.GetAsync(default);
        Assert.Equal(("fixed", false, 10.0m), (shown.Source, shown.Live, shown.MadPerUsd));
    }

    [Fact]
    public async Task After_a_failure_the_last_rate_is_kept_while_recent_then_the_fixed_one_is_shown()
    {
        var (rates, _, clock) = Create(call => call == 1 ? Json(Good) : throw new HttpRequestException("unreachable"));
        Assert.True((await rates.GetAsync(default)).Live);

        clock.Advance(TimeSpan.FromHours(13));   // due again; the read fails
        Assert.Equal(10.0409m, (await rates.GetAsync(default)).MadPerUsd);

        clock.Advance(TimeSpan.FromHours(60));   // the last good rate was PUBLISHED 85 hours ago: too old to be shown
        var shown = await rates.GetAsync(default);
        Assert.Equal(("fixed", false), (shown.Source, shown.Live));
    }

    [Fact]
    public async Task A_rate_the_source_published_too_long_ago_is_never_shown_and_a_future_date_is_not_believed()
    {
        // 2026-11-26 00:02 UTC: four and a half days before the clock, although the source still answers with it.
        var (stale, _, _) = Create(_ => Json("""{"result":"success","base_code":"USD","time_last_update_unix":1795651352,"rates":{"MAD":10.2}}"""));
        Assert.Equal(("fixed", false, 10.0m), ((await stale.GetAsync(default)).Source, (await stale.GetAsync(default)).Live, (await stale.GetAsync(default)).MadPerUsd));

        var (future, _, _) = Create(_ => Json("""{"result":"success","base_code":"USD","time_last_update_unix":1830000000,"rates":{"MAD":10.2}}"""));
        Assert.Equal((Start, true), ((await future.GetAsync(default)).AsOf, (await future.GetAsync(default)).Live));
    }

    [Fact]
    public async Task An_oversized_answer_is_not_read()
    {
        var (rates, _, _) = Create(_ => Json(Good));
        Assert.True(ExchangeRateService.MaxAnswerBytes <= 256 * 1024);
        var big = new HttpClient(new Rates(_ => Json(Good + new string(' ', ExchangeRateService.MaxAnswerBytes)))) { MaxResponseContentBufferSize = ExchangeRateService.MaxAnswerBytes };
        await Assert.ThrowsAsync<HttpRequestException>(() => big.GetAsync("https://open.er-api.com/v6/latest/USD"));   // what the registered client does: the read fails, the fixed rate is shown
        Assert.True((await rates.GetAsync(default)).Live);
    }

    [Fact]
    public void Billing_never_depends_on_the_approximate_rates()
    {
        var dependencies = typeof(BillingService).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).ToList();
        Assert.DoesNotContain(typeof(ExchangeRateService), dependencies);
        Assert.Equal("USD", PlanCatalog.ChargeCurrency);
    }

    [Fact]
    public async Task The_fixed_source_never_calls_the_rate_service()
    {
        var (rates, handler, _) = Create(_ => Json(Good), new DisplayCurrencyOptions { Source = DisplayCurrencyOptions.Fixed, FallbackMadPerUsd = 10.1m });
        Assert.Equal(new MadDisplayRate(10.1m, null, "fixed", null, Live: false), await rates.GetAsync(default));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("bank", "https://open.er-api.com/v6/latest/USD", 10.0)]
    [InlineData("exchangerate-api", "http://open.er-api.com/v6/latest/USD", 10.0)]
    [InlineData("exchangerate-api", "https://open.er-api.com/v6/latest/USD", 0.5)]
    [InlineData("fixed", "https://open.er-api.com/v6/latest/USD", 500)]
    public void Invalid_display_settings_are_refused(string source, string url, double fallback)
    {
        Assert.False(DisplayCurrencyOptions.IsValid(new DisplayCurrencyOptions { Source = source, Url = url, FallbackMadPerUsd = (decimal)fallback }));
        Assert.True(DisplayCurrencyOptions.IsValid(new DisplayCurrencyOptions()));
    }
}

/// <summary>
/// The Paddle SANDBOX catalog's identifiers in the local development configuration: sandbox only (anything else stops the Gateway), exactly one price per paid plan, and no
/// secret (API key, webhook secret, client token) in any committed configuration file.
/// </summary>
public sealed class PaddleCatalogTests
{
    private static string RepoRoot()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Awid.slnx"))) root = Path.GetDirectoryName(root)!;
        return root;
    }

    private static PaddleCatalogOptions Valid() => new()
    {
        Environment = "sandbox", ProductId = "pro_01m8p67dhw3e5wff8x5cw2ags0",
        Prices = new(StringComparer.OrdinalIgnoreCase)
        {
            ["starter"] = "pri_01m8p67dnn8yjjjf7v28m4k6zt", ["pro"] = "pri_01m8p67dtn6f2sk99zg6q352sr", ["business"] = "pri_01m8p67dz82bam60wqbjzar6g0",
        },
    };

    [Fact]
    public void Only_a_complete_sandbox_catalog_is_accepted()
    {
        Assert.Null(new PaddleCatalogOptions().Problem());   // absent: nothing configured
        Assert.Null(new PaddleCatalogOptions().Problem(production: true));
        Assert.Null(Valid().Problem());
        Assert.Contains("Production", Valid().Problem(production: true));   // the sandbox is never accepted in Production

        foreach (var environment in new[] { "live", "Sandbox", "staging" })
        {
            var wrong = Valid();
            wrong.Environment = environment;
            Assert.Contains("must be \"sandbox\" or \"production\"", wrong.Problem());
        }

        // "production" names the LIVE environment: accepted only where the Gateway runs as Production, with live credentials (PaddleLiveModeTests has the whole matrix).
        var live = Valid();
        live.Environment = "production";
        Assert.Contains("only in the Production environment", live.Problem());

        var missing = Valid();
        missing.Prices.Remove("business");
        Assert.NotNull(missing.Problem());

        var free = Valid();
        free.Prices["free"] = "pri_01m8p67dz82bam60wqbjzar6g1";   // Free has no Paddle price
        Assert.NotNull(free.Problem());

        var shared = Valid();
        shared.Prices["pro"] = shared.Prices["starter"];
        Assert.NotNull(shared.Problem());

        var notAnId = Valid();
        notAnId.Prices["pro"] = "pdl_sdbx_apikey_FAKE_NOT_A_PRICE";
        Assert.NotNull(notAnId.Problem());

        var product = Valid();
        product.ProductId = "pri_01m8p67dhw3e5wff8x5cw2ags0";
        Assert.NotNull(product.Problem());
    }

    [Fact]
    public void Only_sandbox_credentials_are_accepted_and_no_message_repeats_them()
    {
        const string liveKey = "pdl_live_apikey_FAKE_TEST_VALUE_NOT_A_KEY";
        const string liveToken = "live_FAKE_TEST_VALUE_NOT_A_TOKEN";
        var sandbox = Valid();
        sandbox.ApiKey = "pdl_sdbx_apikey_FAKE_TEST_VALUE_NOT_A_KEY";
        sandbox.ClientToken = "test_FAKE_TEST_VALUE_NOT_A_TOKEN";
        sandbox.WebhookSecret = "pdl_ntfset_FAKE_TEST_VALUE_NOT_A_SECRET";
        Assert.Null(sandbox.Problem());

        var live = Valid();
        live.ApiKey = liveKey;
        Assert.Contains("SANDBOX API key", live.Problem());
        Assert.DoesNotContain("FAKE_TEST_VALUE", live.Problem());

        var token = Valid();
        token.ClientToken = liveToken;
        Assert.Contains("SANDBOX client-side token", token.Problem());
        Assert.DoesNotContain(liveToken, token.Problem());

        var onlyKey = new PaddleCatalogOptions { ApiKey = sandbox.ApiKey };   // a credential alone still needs the whole sandbox section
        Assert.NotNull(onlyKey.Problem());
        Assert.Equal("https://sandbox-api.paddle.com", sandbox.ApiBaseUrl);
    }

    [Fact]
    public void Each_sandbox_price_maps_back_to_its_plan()
    {
        var options = Valid();
        Assert.Equal(("starter", "pro", "business"), (options.PlanForPrice("pri_01m8p67dnn8yjjjf7v28m4k6zt"), options.PlanForPrice("pri_01m8p67dtn6f2sk99zg6q352sr"), options.PlanForPrice("pri_01m8p67dz82bam60wqbjzar6g0")));
        Assert.Null(options.PlanForPrice("pri_01m8p67dz82bam60wqbjzar6g1"));
        Assert.Null(options.PlanForPrice(null));
    }

    [Fact]
    public void The_development_configuration_holds_the_sandbox_catalog_for_exactly_the_paid_plans()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Awid.Gateway", "appsettings.Development.json")));
        var section = json.RootElement.GetProperty("Billing").GetProperty("Paddle");
        var options = new PaddleCatalogOptions
        {
            Environment = section.GetProperty("Environment").GetString(), ProductId = section.GetProperty("ProductId").GetString(),
            Prices = section.GetProperty("Prices").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase),
        };
        Assert.Null(options.Problem());
        Assert.Equal(PlanCatalog.All.Where(p => p.Paid).Select(p => p.Id).Order(), options.Prices.Keys.Order());
        Assert.Equal(new[] { "Environment", "Prices", "ProductId" }, section.EnumerateObject().Select(p => p.Name).Order());   // identifiers only: no key, secret or token here

        // Nowhere else either: the production configuration names no Paddle catalog.
        using var production = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "Awid.Gateway", "appsettings.json")));
        Assert.False(production.RootElement.TryGetProperty("Billing", out var billing) && billing.TryGetProperty("Paddle", out _));
    }

    [Fact]
    public void No_committed_configuration_holds_a_paddle_secret()
    {
        var root = RepoRoot();
        var files = Directory.EnumerateFiles(root, "appsettings*.json", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(root, "*.env.example", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "dashboard", "src"), "*.*", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains("node_modules"))
            .ToList();
        Assert.NotEmpty(files);
        // API keys (pdl_sdbx_apikey_ / pdl_live_apikey_), notification secrets (pdl_ntfset_) and client-side tokens (test_ / live_ followed by the token).
        var secret = new System.Text.RegularExpressions.Regex(@"pdl_(sdbx|live)_apikey_|pdl_ntfset_|\b(test|live)_[0-9a-f]{20,}");
        Assert.Empty(files.Where(f => secret.IsMatch(File.ReadAllText(f))));
    }
}
