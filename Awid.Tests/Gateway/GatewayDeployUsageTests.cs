using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Awid.ControlPlane.Data;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Deploy usage reporting against the REAL Gateway endpoint (<c>POST /api/internal/usage</c>, real database), through the real
/// <c>UsageReporter</c> and <c>CoreApiClient</c>. The Gateway's contract is authoritative: a report is a user, a deployment name, a day and the compute minutes
/// and bandwidth bytes of that day. A report the Gateway did not accept must never be marked as reported.
/// </summary>
public sealed class GatewayDeployUsageTests
{
    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class Stack : IAsyncDisposable
    {
        private Stack(string secret) => CoreSecret = secret;

        public string CoreSecret { get; }

        public ControlPlaneHost Host { get; private set; } = null!;

        public UsageRig Rig { get; private set; } = null!;

        public Guid UserId { get; private set; }

        public static async Task<Stack> StartAsync(string? deployPresentsSecret = null)
        {
            var stack = new Stack($"test-core-{Guid.NewGuid():N}");
            stack.Host = await ControlPlaneHost.StartAsync(new Dictionary<string, string?>
            {
                ["Gateway:DeployServiceTokenSha256"] = Sha256(stack.CoreSecret),
            });
            try
            {
                using var user = await stack.Host.CreateUserAsync("usage@example.com");
                await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
                stack.UserId = await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Users
                    .Where(u => u.Email == "usage@example.com").Select(u => u.Id).SingleAsync();
                stack.Rig = new UsageRig(stack.Host.Gateway.BaseUri.GetLeftPart(UriPartial.Authority), deployPresentsSecret ?? stack.CoreSecret);
                return stack;
            }
            catch
            {
                await stack.Host.DisposeAsync();
                throw;
            }
        }

        public async Task<List<UsageDaily>> RowsAsync()
        {
            await using var scope = Host.Gateway.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AwidDbContext>().UsageDaily.AsNoTracking().OrderBy(u => u.Subdomain).ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (Rig is not null) await Rig.DisposeAsync();
            }
            finally
            {
                await Host.DisposeAsync();
            }
        }
    }

    /// <summary>The report is stamped with the UTC day it is made on; a test that straddles midnight accepts either day.</summary>
    private static DateOnly[] TodayCandidates(DateOnly before) => [before, DateOnly.FromDateTime(DateTime.UtcNow)];

    [PostgresFact]
    public async Task A_report_creates_the_usage_row_for_the_user_deployment_day_and_window()
    {
        await using var stack = await Stack.StartAsync();
        var before = DateOnly.FromDateTime(DateTime.UtcNow);
        var beforeTime = DateTimeOffset.UtcNow;
        stack.Rig.Seed("dep-1", stack.UserId, "usage-app", TimeSpan.FromMinutes(42));

        await stack.Rig.ReportAsync();

        var row = Assert.Single(await stack.RowsAsync());
        Assert.Equal(stack.UserId, row.UserId);
        Assert.Equal("usage-app", row.Subdomain);                 // the deployment's name is the usage key
        Assert.Contains(row.Day, TodayCandidates(before));
        Assert.Equal(42L, row.ComputeMinutes);                    // the whole window since creation
        Assert.Equal(0L, row.DeployBandwidthBytes);               // the Deploy API measures none yet: 0, not "unknown"

        var stamped = Assert.NotNull(stack.Rig.Repo.Find("dep-1")!.LastUsageReportedAt);
        Assert.InRange(stamped, beforeTime, DateTimeOffset.UtcNow);
    }

    [PostgresFact]
    public async Task Each_deployment_is_reported_under_its_own_name_and_a_later_window_adds_to_the_same_row()
    {
        await using var stack = await Stack.StartAsync();
        stack.Rig.Seed("dep-a", stack.UserId, "app-a", TimeSpan.FromMinutes(30));
        stack.Rig.Seed("dep-b", stack.UserId, "app-b", TimeSpan.FromMinutes(5));

        await stack.Rig.ReportAsync();
        Assert.Equal([("app-a", 30L), ("app-b", 5L)], (await stack.RowsAsync()).Select(r => (r.Subdomain, r.ComputeMinutes!.Value)).ToArray());

        // Ten more minutes pass for app-a only (its last report moves back); the Gateway adds the new window to the same day's row.
        stack.Rig.Repo.Find("dep-a")!.LastUsageReportedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10);
        stack.Rig.Repo.Find("dep-b")!.LastUsageReportedAt = DateTimeOffset.UtcNow;   // nothing new: under a minute, skipped
        await stack.Rig.ReportAsync();

        Assert.Equal([("app-a", 40L), ("app-b", 5L)], (await stack.RowsAsync()).Select(r => (r.Subdomain, r.ComputeMinutes!.Value)).ToArray());
    }

    [PostgresFact]
    public async Task A_report_the_gateway_rejects_is_not_marked_reported_and_the_whole_window_is_reported_when_it_is_accepted()
    {
        await using var stack = await Stack.StartAsync(deployPresentsSecret: $"test-wrong-{Guid.NewGuid():N}");   // the Gateway answers 401
        stack.Rig.Seed("dep-1", stack.UserId, "retry-app", TimeSpan.FromMinutes(42));

        await stack.Rig.ReportAsync();

        Assert.Empty(await stack.RowsAsync());
        Assert.Null(stack.Rig.Repo.Find("dep-1")!.LastUsageReportedAt);          // still eligible: the window keeps growing

        // The next reporting cycle (the existing 10-minute mechanism) with working credentials reports everything since creation, once.
        stack.Rig.Options.DeployCoreServiceSecret = stack.CoreSecret;
        await stack.Rig.ReportAsync();

        var row = Assert.Single(await stack.RowsAsync());
        Assert.Equal(42L, row.ComputeMinutes);
        Assert.NotNull(stack.Rig.Repo.Find("dep-1")!.LastUsageReportedAt);

        await stack.Rig.ReportAsync();                                             // nothing new since: no second report of the same minutes
        Assert.Equal(42L, Assert.Single(await stack.RowsAsync()).ComputeMinutes);
    }

    [PostgresFact]
    public async Task The_client_records_exactly_the_compute_and_bandwidth_it_is_given_for_the_day_it_is_given()
    {
        await using var stack = await Stack.StartAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var earlier = today.AddDays(-3);

        await stack.Rig.WithClientAsync(async client =>
        {
            await client.RecordUsageAsync(stack.UserId, "bw-app", today, 12, 1234, CancellationToken.None);
            await client.RecordUsageAsync(stack.UserId, "bw-app", today, 3, 100, CancellationToken.None);       // added to the same day's row
            await client.RecordUsageAsync(stack.UserId, "bw-app", earlier, 7, 5, CancellationToken.None);       // another day: its own row
        });

        var rows = (await stack.RowsAsync()).OrderBy(r => r.Day).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal((earlier, "bw-app", 7L, 5L), (rows[0].Day, rows[0].Subdomain, rows[0].ComputeMinutes!.Value, rows[0].DeployBandwidthBytes!.Value));
        Assert.Equal((today, "bw-app", 15L, 1334L), (rows[1].Day, rows[1].Subdomain, rows[1].ComputeMinutes!.Value, rows[1].DeployBandwidthBytes!.Value));
        Assert.All(rows, r => Assert.Equal(stack.UserId, r.UserId));
    }

    [PostgresFact]
    public async Task The_client_throws_when_the_gateway_refuses_a_report_and_records_nothing()
    {
        await using var stack = await Stack.StartAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await stack.Rig.WithClientAsync(async client =>
        {
            // A report the Gateway's own validation refuses (no deployment name): 400, surfaced as an exception with the status.
            var bad = await Assert.ThrowsAsync<HttpRequestException>(() => client.RecordUsageAsync(stack.UserId, "", today, 5, 0, CancellationToken.None));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        });

        stack.Rig.Options.DeployCoreServiceSecret = $"test-wrong-{Guid.NewGuid():N}";
        await stack.Rig.WithClientAsync(async client =>
        {
            var denied = await Assert.ThrowsAsync<HttpRequestException>(() => client.RecordUsageAsync(stack.UserId, "app", today, 5, 0, CancellationToken.None));
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, denied.StatusCode);
        });

        Assert.Empty(await stack.RowsAsync());
    }

    [PostgresFact]
    public async Task A_report_for_a_user_the_gateway_does_not_know_fails_and_is_not_marked_reported_while_other_deployments_are_reported()
    {
        await using var stack = await Stack.StartAsync();
        stack.Rig.Seed("dep-ghost", Guid.NewGuid(), "ghost-app", TimeSpan.FromMinutes(20));   // an owner the Gateway has never heard of
        stack.Rig.Seed("dep-real", stack.UserId, "real-app", TimeSpan.FromMinutes(20));

        await stack.Rig.ReportAsync();

        Assert.Null(stack.Rig.Repo.Find("dep-ghost")!.LastUsageReportedAt);
        Assert.NotNull(stack.Rig.Repo.Find("dep-real")!.LastUsageReportedAt);
        var row = Assert.Single(await stack.RowsAsync());
        Assert.Equal("real-app", row.Subdomain);
    }
}
