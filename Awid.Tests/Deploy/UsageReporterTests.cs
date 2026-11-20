using Awid.Deploy;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Deploy;

/// <summary>
/// What <c>UsageReporter</c> sends to the Core and when it counts a report as made, against a stand-in Core that can answer anything (no database needed).
/// The authoritative proof that the Gateway really accepts these requests is <c>GatewayDeployUsageTests</c>, which uses the real endpoint.
/// The rule under test: LastUsageReportedAt moves only after the Core accepted the report (a 2xx answer); every other outcome leaves it, so the minutes stay
/// owed and go out with the next regular cycle. There is no retry inside a cycle.
/// </summary>
public sealed class UsageReporterTests
{
    private const string Secret = "usage-test-core-secret";

    private sealed record Call(string? Authorization, JsonElement Body);

    /// <summary>A request to anything other than the usage endpoint (for example the target of a redirect).</summary>
    private sealed record Other(string Method, string Path, string? Authorization);

    /// <summary>An answer that is only a status and a Location header, like a redirect from a proxy.</summary>
    private sealed class RedirectResult(int status, string location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = status;
            httpContext.Response.Headers.Location = location;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A Core whose usage endpoint answers with <c>respond</c>; returning null cuts the connection instead of answering. Requests for which <c>hang</c> is true
    /// are never answered (until the client gives up or disconnects), which makes a request time out deterministically, however short the client's timeout is.
    /// </summary>
    private sealed class CoreStub : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<Call> _calls = [];
        private readonly List<Other> _others = [];
        private readonly TaskCompletionSource _firstCall = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private CoreStub(WebApplication app, string address)
        {
            _app = app;
            Address = address;
        }

        public string Address { get; }

        public IReadOnlyList<Call> Calls { get { lock (_calls) return [.. _calls]; } }

        public IReadOnlyList<Other> Others { get { lock (_others) return [.. _others]; } }

        /// <summary>Completes when the first usage request has arrived.</summary>
        public Task FirstCallArrived => _firstCall.Task;

        public static async Task<CoreStub> StartAsync(Func<Call, IResult?> respond, Func<Call, bool>? hang = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            CoreStub? self = null;
            app.MapPost("/api/internal/usage", async (HttpContext context) =>
            {
                var body = (await JsonDocument.ParseAsync(context.Request.Body)).RootElement.Clone();
                var call = new Call(context.Request.Headers.Authorization.ToString(), body);
                lock (self!._calls) self._calls.Add(call);
                self._firstCall.TrySetResult();
                if (hang?.Invoke(call) == true)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); } catch (OperationCanceledException) { }
                    return Results.Empty;
                }

                var answer = respond(call);
                if (answer is null)
                {
                    context.Abort();
                    return Results.Empty;
                }

                return answer;
            });
            app.MapFallback((HttpContext context) =>
            {
                lock (self!._others) self._others.Add(new Other(context.Request.Method, context.Request.Path, context.Request.Headers.Authorization.ToString()));
                return Results.Ok();
            });
            await app.StartAsync();
            self = new CoreStub(app, app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First());
            return self;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private static readonly Guid Owner = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public async Task The_report_is_exactly_the_request_the_gateways_usage_endpoint_expects()
    {
        await using var core = await CoreStub.StartAsync(_ => Results.Ok());
        await using var rig = new UsageRig(core.Address, Secret);
        var before = DateOnly.FromDateTime(DateTime.UtcNow);
        rig.Seed("dep-1", Owner, "contract-app", TimeSpan.FromMinutes(15));

        await rig.ReportAsync();

        var call = Assert.Single(core.Calls);
        Assert.Equal($"Bearer {Secret}", call.Authorization);
        Assert.Equal(["bandwidthBytes", "computeMinutes", "day", "deploymentName", "userId"],
            call.Body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());   // no field the Gateway does not know, none missing
        Assert.Equal(Owner, Guid.Parse(call.Body.GetProperty("userId").GetString()!));
        Assert.Equal("contract-app", call.Body.GetProperty("deploymentName").GetString());
        Assert.Equal(15L, call.Body.GetProperty("computeMinutes").GetInt64());
        Assert.Equal(0L, call.Body.GetProperty("bandwidthBytes").GetInt64());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", call.Body.GetProperty("day").GetString()!);
        Assert.Contains(DateOnly.ParseExact(call.Body.GetProperty("day").GetString()!, "yyyy-MM-dd"),
            new[] { before, DateOnly.FromDateTime(DateTime.UtcNow) });
        Assert.NotNull(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    public async Task A_report_the_core_does_not_accept_is_not_marked_reported_and_is_not_retried_within_the_cycle(int status)
    {
        await using var core = await CoreStub.StartAsync(_ => Results.StatusCode(status));
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-1", Owner, "refused-app", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();

        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
        Assert.Single(core.Calls);                                   // one attempt per cycle, no retry loop

        await rig.ReportAsync();                                      // the next cycle tries again, and covers the same, longer, window
        Assert.Equal(2, core.Calls.Count);
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(302)]
    [InlineData(308)]
    public async Task The_client_throws_with_the_status_when_the_core_does_not_accept_a_report(int status)
    {
        await using var core = await CoreStub.StartAsync(_ => status is >= 300 and < 400 ? new RedirectResult(status, "/redirected") : Results.StatusCode(status));
        await using var rig = new UsageRig(core.Address, Secret);

        await rig.WithClientAsync(async client =>
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(
                () => client.RecordUsageAsync(Owner, "app", DateOnly.FromDateTime(DateTime.UtcNow), 5, 0, CancellationToken.None));
            Assert.Equal((System.Net.HttpStatusCode)status, failure.StatusCode);
        });
    }

    [Fact]
    public async Task A_connection_cut_before_any_answer_is_not_marked_reported()
    {
        await using var core = await CoreStub.StartAsync(_ => null);
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-1", Owner, "cut-app", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();

        Assert.Single(core.Calls);
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(200, "not json at all <html>")]
    [InlineData(200, "{\"unexpected\":true}")]
    [InlineData(204, null)]
    public async Task The_answer_to_a_report_is_its_status_only_so_any_body_after_a_2xx_is_a_success(int status, string? body)
    {
        // The usage endpoint's contract has no response body, so there is nothing to be malformed: acceptance is the 2xx status.
        await using var core = await CoreStub.StartAsync(_ => body is null ? Results.StatusCode(status) : Results.Text(body, "application/json", statusCode: status));
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-1", Owner, "ok-app", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();

        Assert.NotNull(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }

    [Fact]
    public async Task One_deployments_failed_report_does_not_stop_the_others_and_only_it_stays_unreported()
    {
        await using var core = await CoreStub.StartAsync(call =>
            call.Body.GetProperty("deploymentName").GetString() == "bad-app" ? Results.StatusCode(500) : Results.Ok());
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-bad", Owner, "bad-app", TimeSpan.FromMinutes(20));
        rig.Seed("dep-good", Owner, "good-app", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();

        Assert.Null(rig.Repo.Find("dep-bad")!.LastUsageReportedAt);
        Assert.NotNull(rig.Repo.Find("dep-good")!.LastUsageReportedAt);
        Assert.Equal(2, core.Calls.Count);
    }

    [Fact]
    public async Task Less_than_a_minute_of_usage_is_not_reported_and_not_marked()
    {
        await using var core = await CoreStub.StartAsync(_ => Results.Ok());
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-1", Owner, "young-app", TimeSpan.FromSeconds(20));

        await rig.ReportAsync();

        Assert.Empty(core.Calls);
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }

    // ---- the client's production wiring ---------------------------------------------------------------------------------------------------

    [Fact]
    public void The_shared_registration_gives_the_core_api_client_a_30_second_timeout()
    {
        using var services = new ServiceCollection().AddCoreApiHttpClient().Services.BuildServiceProvider();

        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient("core-api");

        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal("core-api", CoreApiHttpClient.Name);
    }

    [Fact]
    public void The_production_host_registers_the_core_api_client_only_through_the_shared_registration()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Awid.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);

        var program = File.ReadAllText(Path.Combine(dir.FullName, "Awid.Deploy", "Program.cs"));

        Assert.Contains("AddCoreApiHttpClient()", program);
        Assert.DoesNotContain("AddHttpClient(\"core-api\")", program);   // a second, plain registration would bring back redirects and the default timeout
    }

    // ---- redirects ---------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task A_redirect_is_not_followed_is_not_a_successful_report_and_the_service_token_goes_nowhere_else(int status)
    {
        await using var destination = await CoreStub.StartAsync(_ => Results.Ok());   // would answer 200 to anything
        await using var core = await CoreStub.StartAsync(_ => new RedirectResult(status, $"{destination.Address}/redirected"));
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-1", Owner, "redirected-app", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();

        // The token was on the request the Core received, so there was something to leak ...
        Assert.Equal($"Bearer {Secret}", Assert.Single(core.Calls).Authorization);
        // ... and the redirect was not followed at all: the destination never saw a request, with or without the token.
        Assert.Empty(destination.Others);
        Assert.Empty(destination.Calls);
        // A redirect is not an accepted report.
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }

    [Fact]
    public async Task A_redirect_to_another_path_of_the_same_core_is_not_followed_either()
    {
        await using var core = await CoreStub.StartAsync(_ => new RedirectResult(302, "/redirected"));
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-1", Owner, "redirected-app", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();

        Assert.Empty(core.Others);
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }

    // ---- request timeouts versus shutdown ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_request_that_times_out_leaves_only_that_deployment_unreported_and_the_later_ones_are_still_reported()
    {
        await using var core = await CoreStub.StartAsync(_ => Results.Ok(), hang: call => call.Body.GetProperty("deploymentName").GetString() == "slow-app");
        await using var rig = new UsageRig(core.Address, Secret, requestTimeout: TimeSpan.FromSeconds(1));   // only the hung request waits this long; the healthy ones answer at once
        rig.Seed("dep-slow", Owner, "slow-app", TimeSpan.FromMinutes(20));
        rig.Seed("dep-fast", Owner, "fast-app", TimeSpan.FromMinutes(20));
        rig.Seed("dep-later", Owner, "later-app", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();   // returns normally: a request timeout is not a shutdown

        Assert.Equal(["slow-app", "fast-app", "later-app"], core.Calls.Select(c => c.Body.GetProperty("deploymentName").GetString()).ToArray());
        Assert.Null(rig.Repo.Find("dep-slow")!.LastUsageReportedAt);                // still owed
        Assert.NotNull(rig.Repo.Find("dep-fast")!.LastUsageReportedAt);
        Assert.NotNull(rig.Repo.Find("dep-later")!.LastUsageReportedAt);
    }

    [Fact]
    public async Task When_every_request_times_out_each_deployment_is_tried_once_none_is_marked_and_the_cycle_ends_normally()
    {
        await using var core = await CoreStub.StartAsync(_ => Results.Ok(), hang: _ => true);
        await using var rig = new UsageRig(core.Address, Secret, requestTimeout: TimeSpan.FromSeconds(1));
        rig.Seed("dep-1", Owner, "app-1", TimeSpan.FromMinutes(20));
        rig.Seed("dep-2", Owner, "app-2", TimeSpan.FromMinutes(20));

        await rig.ReportAsync();

        Assert.Equal(2, core.Calls.Count);
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
        Assert.Null(rig.Repo.Find("dep-2")!.LastUsageReportedAt);
    }

    [Fact]
    public async Task Shutdown_during_a_request_ends_the_cycle_promptly_without_reporting_the_rest_or_marking_anything()
    {
        await using var core = await CoreStub.StartAsync(_ => Results.Ok(), hang: _ => true);
        await using var rig = new UsageRig(core.Address, Secret);   // a cancellation that waited for the request timeout would miss the bound below
        rig.Seed("dep-1", Owner, "app-1", TimeSpan.FromMinutes(20));
        rig.Seed("dep-2", Owner, "app-2", TimeSpan.FromMinutes(20));
        using var shutdown = new CancellationTokenSource();

        var cycle = rig.ReportAsync(shutdown.Token);
        await core.FirstCallArrived.WaitAsync(TimeSpan.FromSeconds(10));
        await shutdown.CancelAsync();                                // the host is stopping while the first request is in flight
        await cycle.WaitAsync(TimeSpan.FromSeconds(10));             // returns (does not throw) and does not wait for the request timeout

        Assert.Single(core.Calls);                                    // the second deployment was not started
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
        Assert.Null(rig.Repo.Find("dep-2")!.LastUsageReportedAt);
    }

    [Fact]
    public async Task A_cycle_started_after_shutdown_began_reports_nothing()
    {
        await using var core = await CoreStub.StartAsync(_ => Results.Ok());
        await using var rig = new UsageRig(core.Address, Secret);
        rig.Seed("dep-1", Owner, "app-1", TimeSpan.FromMinutes(20));
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();

        await rig.ReportAsync(shutdown.Token);

        Assert.Empty(core.Calls);
        Assert.Null(rig.Repo.Find("dep-1")!.LastUsageReportedAt);
    }
}
