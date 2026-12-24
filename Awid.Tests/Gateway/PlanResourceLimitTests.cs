using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// The per-deployment resource ceilings of each plan (memory, CPU, disk), enforced end to end: the real Gateway decides the plan from real subscription rows, the real Deploy API
/// checks every creation and update against it, through the real proxy and straight to the Deploy API (a script skipping the CLI). A request above the plan is REFUSED (422) with
/// what was asked and what the plan allows; nothing is created or changed and nothing is silently reduced. The numbers come from <see cref="PlanCatalog"/>, never repeated here.
/// </summary>
public sealed class PlanResourceLimitTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    /// <summary>An active PAID subscription to <paramref name="plan"/>, as a verified payment leaves it.</summary>
    private static async Task PaidAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string plan)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.Subscriptions.Add(new Subscription
        {
            Id = Guid.CreateVersion7(), UserId = userId, Product = "deploy", Plan = plan, Status = SubscriptionStatuses.Active, Source = SubscriptionSources.Payment, Provider = "paddle",
            AmountMinor = PlanCatalog.ChargedAmount(PlanCatalog.Find(plan)!), Currency = PlanCatalog.ChargeCurrency, StartsAt = now.AddMinutes(-1), EndsAt = now.AddMonths(1), CreatedAt = now.AddMinutes(-1),
        });
        await db.SaveChangesAsync();
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string planName, string requested, string maximum, string consequence)
    {
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"expected 422, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var problem = await JsonAsync(response);
        Assert.Equal(("Plan limit exceeded", "PLAN_LIMIT_EXCEEDED", planName), (problem.GetProperty("title").GetString(), problem.GetProperty("code").GetString(), problem.GetProperty("planName").GetString()));
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.StartsWith($"Deployment configuration exceeds your {planName} plan limits.", detail);
        Assert.Contains($"Requested {requested} (maximum {maximum}).", detail);
        Assert.Contains("Reduce the requested resources or upgrade your plan.", detail);
        Assert.EndsWith(consequence, detail);
    }

    private static string Cpu(double cores) => cores.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Every paid plan: exactly its ceilings are accepted and recorded as asked; one step above any ceiling is refused, for a creation and for an update, through the proxy and
    /// directly; the limits the CLI reads say the same.
    /// </summary>
    [PostgresTheory]
    [InlineData("starter")]
    [InlineData("pro")]
    [InlineData("business")]
    public async Task Each_paid_plan_accepts_exactly_its_ceilings_and_refuses_anything_above_them(string plan)
    {
        var definition = PlanCatalog.Find(plan)!;
        var limits = definition.Limits;
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync($"{plan}-resources@example.com", deployAccess: false);
        using var _ = user;
        await PaidAsync(stack, userId, plan);

        // What the CLI reads before a build: the same plan and numbers.
        using (var read = await user.Http.GetAsync("/api/deploy/limits"))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            var body = await JsonAsync(read);
            Assert.Equal(("subscription", plan, definition.Name), (body.GetProperty("access").GetString(), body.GetProperty("plan").GetString(), body.GetProperty("planName").GetString()));
            var l = body.GetProperty("limits");
            Assert.Equal((limits.MaxMemoryMb, limits.MaxCpuCores, limits.MaxDiskMb), (l.GetProperty("maxMemoryMb").GetInt32(), l.GetProperty("maxCpuCores").GetDouble(), l.GetProperty("maxDiskMb").GetInt32()));
        }

        // Above each ceiling, one at a time: refused, through the proxy and straight to the Deploy API (an API call that skips the CLI), and nothing is created.
        using (var memory = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("over-memory", userId, memoryMb: limits.MaxMemoryMb * 2)))
            await AssertRefusedAsync(memory, definition.Name, $"RAM: {limits.MaxMemoryMb * 2} MB", $"{limits.MaxMemoryMb} MB", "Nothing was created.");
        using (var cpu = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody("over-cpu", userId, cpuCores: 1.0)))
            await AssertRefusedAsync(cpu, definition.Name, "CPU: 1 CPU", $"{Cpu(limits.MaxCpuCores)} CPU", "Nothing was created.");
        using (var disk = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody("over-disk", userId, diskMb: limits.MaxDiskMb + 1)))
            await AssertRefusedAsync(disk, definition.Name, $"Disk: {limits.MaxDiskMb + 1} MB", $"{limits.MaxDiskMb} MB", "Nothing was created.");
        Assert.Empty(stack.DeployApi.Repo.All);
        Assert.Empty(stack.DeployApi.Runtime.StartCalls);

        // Exactly at every ceiling: accepted, and the record (what the dashboard and the CLI show) is what was asked, which is what runs.
        string id;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments",
                   GatewayDeployCompositionTests.CreateBody($"{plan}-at-limit", userId, memoryMb: limits.MaxMemoryMb, cpuCores: limits.MaxCpuCores, diskMb: limits.MaxDiskMb)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var body = await JsonAsync(created);
            id = body.GetProperty("deploymentId").GetString()!;
            Assert.Equal((limits.MaxMemoryMb, limits.MaxCpuCores, limits.MaxDiskMb), (body.GetProperty("memoryMb").GetInt32(), body.GetProperty("cpuCores").GetDouble(), body.GetProperty("diskMb").GetInt32()));
        }
        var row = Assert.Single(stack.DeployApi.Repo.All);
        Assert.Equal((limits.MaxMemoryMb, limits.MaxCpuCores, limits.MaxDiskMb), (row.MemoryMb, row.CpuCores, row.DiskMb));
        var start = Assert.Single(stack.DeployApi.Runtime.StartCalls);
        Assert.Equal((limits.MaxMemoryMb, limits.MaxCpuCores, limits.MaxDiskMb), (start.MemoryMb, start.CpuCores, start.DiskMb));

        // An update above the plan (as the dashboard's form or a push would send it): refused, the deployment is not touched.
        using (var update = await user.Http.PutAsJsonAsync($"/api/deploy/deployments/{id}",
                   GatewayDeployCompositionTests.CreateBody($"{plan}-at-limit", userId, memoryMb: limits.MaxMemoryMb + 512, cpuCores: limits.MaxCpuCores, diskMb: limits.MaxDiskMb)))
            await AssertRefusedAsync(update, definition.Name, $"RAM: {limits.MaxMemoryMb + 512} MB", $"{limits.MaxMemoryMb} MB", "Your deployment was not changed.");
        Assert.Empty(stack.DeployApi.Runtime.ReplaceCalls);
        Assert.Equal((limits.MaxMemoryMb, limits.MaxCpuCores, limits.MaxDiskMb), (row.MemoryMb, row.CpuCores, row.DiskMb));

        // Within the plan, the same update goes through.
        using (var update = await user.Http.PutAsJsonAsync($"/api/deploy/deployments/{id}", GatewayDeployCompositionTests.CreateBody($"{plan}-at-limit", userId, memoryMb: 256)))
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(256, Assert.Single(stack.DeployApi.Runtime.ReplaceCalls).MemoryMb);
    }

    /// <summary>The case that was reported: a Starter subscription asking for 1024 MB, or for 1 vCPU, is refused with its own numbers; 512 MB and 0.25 vCPU are accepted.</summary>
    [PostgresFact]
    public async Task Starter_accepts_512_MB_and_a_quarter_CPU_and_refuses_1024_MB_or_one_CPU()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("starter-report@example.com", deployAccess: false);
        using var _ = user;
        await PaidAsync(stack, userId, PlanCatalog.Starter);

        using (var ram = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("big-ram", userId, memoryMb: 1024)))
            await AssertRefusedAsync(ram, "Starter", "RAM: 1024 MB", "512 MB", "Nothing was created.");
        using (var cpu = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("big-cpu", userId, cpuCores: 1)))
            await AssertRefusedAsync(cpu, "Starter", "CPU: 1 CPU", "0.25 CPU", "Nothing was created.");
        using (var both = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("big-both", userId, memoryMb: 1024, cpuCores: 1)))
        {
            var problem = await JsonAsync(both);
            Assert.Equal(["memory", "cpu"], problem.GetProperty("exceeded").EnumerateArray().Select(e => e.GetProperty("resource").GetString()).ToArray());   // every excess is named at once
        }
        Assert.Empty(stack.DeployApi.Repo.All);

        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("fits", userId, memoryMb: 512, cpuCores: 0.25)))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal((512, 0.25), stack.DeployApi.Repo.All.Select(d => (d.MemoryMb, d.CpuCores)).Single());
    }

    /// <summary>The Free plan has no AWID Deploy: the limits say so in the words a creation is refused with, and a creation (whatever it asks for) is refused before any limit.</summary>
    [PostgresFact]
    public async Task A_free_account_reads_why_it_cannot_deploy_and_is_refused_whatever_it_asks_for()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("free-resources@example.com", deployAccess: false);
        using var _ = user;

        using (var read = await user.Http.GetAsync("/api/deploy/limits"))
        {
            var body = await JsonAsync(read);
            Assert.Equal(("none", JsonValueKind.Null), (body.GetProperty("access").GetString(), body.GetProperty("limits").ValueKind));
            Assert.Contains("AWID Deploy needs an active Starter, Pro or Business plan", body.GetProperty("detail").GetString());
        }
        foreach (var body in new[] { GatewayDeployCompositionTests.CreateBody("free-small", userId, memoryMb: 128), GatewayDeployCompositionTests.CreateBody("free-big", userId, memoryMb: 4096, cpuCores: 4) })
        {
            using var refused = await stack.DeployDirectCreateAsync(userId, body);
            Assert.Equal((HttpStatusCode.Forbidden, "Paid plan required"), (refused.StatusCode, (await JsonAsync(refused)).GetProperty("title").GetString()));
        }
        Assert.Empty(stack.DeployApi.Repo.All);
    }

    /// <summary>The permitted resources follow the subscription: what Starter refuses is accepted as soon as the account holds Business, and the limits the CLI reads change with it.</summary>
    [PostgresFact]
    public async Task Changing_the_subscription_changes_the_permitted_resources_at_once()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("upgrade-resources@example.com", deployAccess: false);
        using var _ = user;
        await PaidAsync(stack, userId, PlanCatalog.Starter);

        using (var refused = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody("half-cpu", userId, cpuCores: 0.5)))
            await AssertRefusedAsync(refused, "Starter", "CPU: 0.5 CPU", "0.25 CPU", "Nothing was created.");

        await PaidAsync(stack, userId, PlanCatalog.Business);   // the highest plan held wins
        using (var read = await user.Http.GetAsync("/api/deploy/limits"))
        {
            var body = await JsonAsync(read);
            Assert.Equal(("Business", PlanCatalog.Find(PlanCatalog.Business)!.Limits.MaxCpuCores), (body.GetProperty("planName").GetString(), body.GetProperty("limits").GetProperty("maxCpuCores").GetDouble()));
        }
        using (var created = await stack.DeployDirectCreateAsync(userId, GatewayDeployCompositionTests.CreateBody("half-cpu", userId, cpuCores: 0.5)))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(0.5, stack.DeployApi.Repo.All.Single().CpuCores);
    }
}
