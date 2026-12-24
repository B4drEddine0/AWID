using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.Deploy.Data;
using Awid.Gateway.ControlPlane;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Awid.Tests.Gateway;

/// <summary>
/// A start, a restart and an environment change run a deployment again with the resources it was SAVED with. After a downgrade those may exceed the owner's plan: each of these
/// operations, by the owner (through the Gateway proxy and straight to the Deploy API) and by an administrator, is then REFUSED (422) before anything is recorded or the container
/// is touched, and the deployment, its configuration and its environment stay exactly as they were. Within the plan they go through; grandfathered grants keep their exception.
/// The plan is decided by the real Gateway from real subscription rows.
/// </summary>
public sealed class PlanSavedConfigurationTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<Guid> SubscribeAsync(GatewayDeployCompositionTests.Stack stack, Guid userId, string plan, string source = SubscriptionSources.Payment, bool legacy = false)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7();
        db.Subscriptions.Add(new Subscription
        {
            Id = id, UserId = userId, Product = "deploy", Plan = plan, Status = SubscriptionStatuses.Active, Source = source, LegacyEntitlement = legacy,
            Provider = source == SubscriptionSources.Payment ? "paddle" : null, AmountMinor = source == SubscriptionSources.Payment ? PlanCatalog.ChargedAmount(PlanCatalog.Find(plan)!) : 0,
            Currency = PlanCatalog.ChargeCurrency, StartsAt = now.AddMinutes(-5), EndsAt = now.AddMonths(1), CreatedAt = now.AddMinutes(-5),
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>The subscription ends (as a downgrade at renewal leaves the old plan).</summary>
    private static async Task EndAsync(GatewayDeployCompositionTests.Stack stack, Guid subscriptionId)
    {
        await using var scope = stack.Host.Gateway.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AwidDbContext>().Subscriptions.Where(s => s.Id == subscriptionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, SubscriptionStatuses.Expired).SetProperty(x => x.EndsAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    /// <summary>An administrator's action as the Gateway's /api/admin forwards it: the service token and the administrators' marker, straight to the Deploy API.</summary>
    private static async Task<HttpResponseMessage> AdminAsync(GatewayDeployCompositionTests.Stack stack, string id, string action)
    {
        using var http = new HttpClient { BaseAddress = new Uri(stack.DeployApi.Address) };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/operator/admin/deployments/{id}/{action}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", stack.GatewayToDeploySecret);
        request.Headers.Add("X-Awid-Operator", "admin");
        request.Headers.Add("X-Awid-Admin-Id", Guid.NewGuid().ToString());
        return await http.SendAsync(request);
    }

    private static object EnvChange(string value) => new { set = new[] { new { name = "GREETING", value } } };

    private static (int, double, int, string, string?, DateTimeOffset?) Snapshot(Deployment d) => (d.MemoryMb, d.CpuCores, d.DiskMb, d.EnvVarsJson, d.Status, d.StopRequestedAt);

    private static async Task AssertSavedRefusalAsync(HttpResponseMessage response, string operation, bool admin = false)
    {
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, $"expected 422, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var problem = await JsonAsync(response);
        Assert.Equal(("Plan limit exceeded", "PLAN_LIMIT_EXCEEDED", "saved", "Starter"),
            (problem.GetProperty("title").GetString(), problem.GetProperty("code").GetString(), problem.GetProperty("configuration").GetString(), problem.GetProperty("planName").GetString()));
        // Business saved 0.5 CPU and 2048 MB of disk; Starter allows 0.25 and 1024 (512 MB of memory fits both).
        Assert.Equal(["cpu", "disk"], problem.GetProperty("exceeded").EnumerateArray().Select(e => e.GetProperty("resource").GetString()).ToArray());
        var detail = problem.GetProperty("detail").GetString()!;
        Assert.Contains($"so it was not {operation}.", detail);
        Assert.Contains("Saved CPU: 0.5 CPU (maximum 0.25 CPU).", detail);
        Assert.Contains("Saved Disk: 2048 MB (maximum 1024 MB).", detail);
        Assert.Contains(admin ? "its owner's current Starter plan limits" : "exceeds your Starter plan limits", detail);
        Assert.EndsWith(admin ? "Nothing was changed." : "Your deployment was not changed.", detail);
    }

    /// <summary>
    /// Created at Business's ceilings, then the owner moves to Starter: a restart, an environment change (both through the proxy and straight to the Deploy API) and an administrator's
    /// restart are refused and change nothing; stopped, neither the owner's start nor an administrator's start runs it. An upgrade lets it start as saved; lowered by an update, it works again.
    /// </summary>
    [PostgresFact]
    public async Task After_a_downgrade_restart_environment_change_start_and_admin_actions_are_refused_and_change_nothing()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("downgraded@example.com", deployAccess: false);
        using var _ = user;
        var business = await SubscribeAsync(stack, userId, PlanCatalog.Business);
        var limits = PlanCatalog.Find(PlanCatalog.Business)!.Limits;

        string id;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments",
                   GatewayDeployCompositionTests.CreateBody("big-app", userId, memoryMb: limits.MaxMemoryMb, cpuCores: limits.MaxCpuCores, diskMb: limits.MaxDiskMb)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            id = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;
        }
        var row = Assert.Single(stack.DeployApi.Repo.All);
        using (var restarted = await user.Http.PostAsync($"/api/deploy/deployments/{id}/restart", null))
            Assert.Equal(HttpStatusCode.OK, restarted.StatusCode);   // within Business: fine
        var replaces = stack.DeployApi.Runtime.ReplaceCalls.Count;
        var starts = stack.DeployApi.Runtime.StartCalls.Count;

        await EndAsync(stack, business);
        await SubscribeAsync(stack, userId, PlanCatalog.Starter);
        var before = Snapshot(stack.DeployApi.Repo.All.Single());

        // The owner's restart: through the proxy, and straight to the Deploy API (a script skipping the Gateway's proxy is checked the same way).
        using (var refused = await user.Http.PostAsync($"/api/deploy/deployments/{id}/restart", null))
            await AssertSavedRefusalAsync(refused, "restarted");
        using (var refused = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/restart"))
            await AssertSavedRefusalAsync(refused, "restarted");

        // An environment change restarts the deployment: refused, and the new value is NOT saved.
        using (var refused = await user.Http.PostAsJsonAsync($"/api/deploy/deployments/{id}/env", EnvChange("hello")))
            await AssertSavedRefusalAsync(refused, "restarted with the new environment (nothing was saved)");
        using (var refused = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/env", EnvChange("hello")))
            await AssertSavedRefusalAsync(refused, "restarted with the new environment (nothing was saved)");

        // An administrator's restart runs on the owner's plan too.
        using (var refused = await AdminAsync(stack, id, "restart"))
            await AssertSavedRefusalAsync(refused, "restarted", admin: true);

        Assert.Equal(before, Snapshot(stack.DeployApi.Repo.All.Single()));   // resources, environment, state: untouched
        Assert.Equal((replaces, starts), (stack.DeployApi.Runtime.ReplaceCalls.Count, stack.DeployApi.Runtime.StartCalls.Count));   // the container was never touched

        // Stopping is always allowed; starting it again is not, by the owner or by an administrator, and the refusal says what a STOPPED deployment can do about it.
        using (var stopped = await user.Http.PostAsync($"/api/deploy/deployments/{id}/stop", null))
            Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        var stoppedState = Snapshot(stack.DeployApi.Repo.All.Single());
        using (var refused = await user.Http.PostAsync($"/api/deploy/deployments/{id}/start", null))
        {
            var body = await refused.Content.ReadAsStringAsync();
            Assert.Contains("A stopped deployment cannot be updated: upgrade your plan to start it, or delete it and create it again within your plan.", body);
            await AssertSavedRefusalAsync(new HttpResponseMessage(refused.StatusCode) { Content = new StringContent(body) }, "started");
        }
        using (var refused = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/start"))
            await AssertSavedRefusalAsync(refused, "started");
        using (var refused = await AdminAsync(stack, id, "start"))
            await AssertSavedRefusalAsync(refused, "started", admin: true);
        Assert.Equal(stoppedState, Snapshot(stack.DeployApi.Repo.All.Single()));
        Assert.Equal(starts, stack.DeployApi.Runtime.StartCalls.Count);

        // A subscription change moves the limits at once: back on Business, the same saved configuration starts, exactly as saved.
        var businessAgain = await SubscribeAsync(stack, userId, PlanCatalog.Business);
        // (From here on straight to the Deploy API, which decides alone: the Gateway proxy allows each user five changes a minute.)
        using (var started = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/start"))
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Equal((limits.MaxMemoryMb, limits.MaxCpuCores, limits.MaxDiskMb), (stack.DeployApi.Runtime.StartCalls[^1].MemoryMb, stack.DeployApi.Runtime.StartCalls[^1].CpuCores, stack.DeployApi.Runtime.StartCalls[^1].DiskMb));

        // Down to Starter again while it runs. The way out for a RUNNING deployment: the owner updates it within Starter (the update is checked as before); then it restarts,
        // changes its environment and is restarted by an administrator normally, with exactly the lowered resources.
        await EndAsync(stack, businessAgain);
        using (var refused = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/restart"))
            await AssertSavedRefusalAsync(refused, "restarted");
        using (var lowered = await user.Http.PutAsJsonAsync($"/api/deploy/deployments/{id}", GatewayDeployCompositionTests.CreateBody("big-app", userId, memoryMb: 512, cpuCores: 0.25, diskMb: 1024)))
            Assert.True(lowered.IsSuccessStatusCode, await lowered.Content.ReadAsStringAsync());
        Assert.Equal((512, 0.25, 1024), stack.DeployApi.Repo.All.Select(d => (d.MemoryMb, d.CpuCores, d.DiskMb)).Single());
        using (var restarted = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/restart"))
            Assert.Equal(HttpStatusCode.OK, restarted.StatusCode);
        using (var changed = await stack.DeployDirectPostAsync(userId, $"/api/deploy/deployments/{id}/env", EnvChange("hello")))
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using (var restarted = await AdminAsync(stack, id, "restart"))
            Assert.Equal(HttpStatusCode.OK, restarted.StatusCode);
        Assert.Equal((512, 0.25, 1024), (stack.DeployApi.Runtime.ReplaceCalls[^1].MemoryMb, stack.DeployApi.Runtime.ReplaceCalls[^1].CpuCores, stack.DeployApi.Runtime.ReplaceCalls[^1].DiskMb));
    }

    /// <summary>A deployment within the current plan restarts, changes its environment, stops and starts as before, for its owner and for an administrator, with exactly its saved resources.</summary>
    [PostgresFact]
    public async Task A_deployment_within_the_current_plan_keeps_restarting_and_starting_normally()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("within-plan@example.com", deployAccess: false);
        using var _ = user;
        await SubscribeAsync(stack, userId, PlanCatalog.Starter);

        string id;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("small-app", userId, memoryMb: 512, cpuCores: 0.25, diskMb: 1024)))
            id = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;

        using (var r = await user.Http.PostAsync($"/api/deploy/deployments/{id}/restart", null)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await user.Http.PostAsJsonAsync($"/api/deploy/deployments/{id}/env", EnvChange("hi"))) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await AdminAsync(stack, id, "restart")) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await user.Http.PostAsync($"/api/deploy/deployments/{id}/stop", null)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await user.Http.PostAsync($"/api/deploy/deployments/{id}/start", null)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await AdminAsync(stack, id, "stop")) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await AdminAsync(stack, id, "start")) Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        Assert.All(stack.DeployApi.Runtime.ReplaceCalls.Concat(stack.DeployApi.Runtime.StartCalls), call => Assert.Equal((512, 0.25, 1024), (call.MemoryMb, call.CpuCores, call.DiskMb)));
        Assert.Equal((512, 0.25, 1024), stack.DeployApi.Repo.All.Select(d => (d.MemoryMb, d.CpuCores, d.DiskMb)).Single());
    }

    /// <summary>
    /// A grandfathered (legacy) Business grant allows 1 vCPU: a deployment saved with it restarts and starts, for its owner and an administrator. An ordinary administrator's grant of
    /// the same plan does not carry that exception, so the same saved configuration is refused for it.
    /// </summary>
    [PostgresFact]
    public async Task A_grandfathered_grant_keeps_its_exception_on_restart_and_an_ordinary_grant_does_not()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("legacy-restart@example.com", deployAccess: false);
        using var _ = user;
        var legacyGrant = await SubscribeAsync(stack, userId, PlanCatalog.Business, SubscriptionSources.Admin, legacy: true);
        var legacyCpu = PlanCatalog.LegacyLimits[PlanCatalog.Business].MaxCpuCores;

        string id;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("legacy-app", userId, cpuCores: legacyCpu)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            id = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;
        }
        using (var r = await user.Http.PostAsync($"/api/deploy/deployments/{id}/restart", null)) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await AdminAsync(stack, id, "restart")) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await AdminAsync(stack, id, "stop")) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        using (var r = await AdminAsync(stack, id, "start")) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(legacyCpu, stack.DeployApi.Runtime.StartCalls[^1].CpuCores);

        // The legacy grant is replaced by an ordinary Business grant: 1 vCPU is no longer allowed, so the saved configuration is refused (and kept as it is).
        await EndAsync(stack, legacyGrant);
        await SubscribeAsync(stack, userId, PlanCatalog.Business, SubscriptionSources.Admin, legacy: false);
        var replaces = stack.DeployApi.Runtime.ReplaceCalls.Count;
        using (var refused = await user.Http.PostAsync($"/api/deploy/deployments/{id}/restart", null))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            var problem = await JsonAsync(refused);
            Assert.Equal("cpu", problem.GetProperty("exceeded").EnumerateArray().Single().GetProperty("resource").GetString());
        }
        using (var refused = await AdminAsync(stack, id, "restart")) Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal(replaces, stack.DeployApi.Runtime.ReplaceCalls.Count);
        Assert.Equal(legacyCpu, stack.DeployApi.Repo.All.Single().CpuCores);
    }

    /// <summary>An administrator cannot run the deployment of an owner who has no Deploy plan any more (here: it ended); nothing is touched.</summary>
    [PostgresFact]
    public async Task An_administrator_cannot_restart_or_start_the_deployment_of_an_owner_without_a_plan()
    {
        await using var stack = await GatewayDeployCompositionTests.Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("no-plan-admin@example.com", deployAccess: false);
        using var _ = user;
        var starter = await SubscribeAsync(stack, userId, PlanCatalog.Starter);
        string id;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", GatewayDeployCompositionTests.CreateBody("orphan-app", userId)))
            id = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;
        using (var r = await AdminAsync(stack, id, "stop")) Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await EndAsync(stack, starter);

        var (replaces, starts) = (stack.DeployApi.Runtime.ReplaceCalls.Count, stack.DeployApi.Runtime.StartCalls.Count);
        foreach (var action in new[] { "restart", "start" })
        {
            using var refused = await AdminAsync(stack, id, action);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var problem = await JsonAsync(refused);
            Assert.Equal("Owner has no Deploy plan", problem.GetProperty("title").GetString());
            Assert.Contains("the owner has no paid plan", problem.GetProperty("detail").GetString());
        }
        Assert.Equal((replaces, starts), (stack.DeployApi.Runtime.ReplaceCalls.Count, stack.DeployApi.Runtime.StartCalls.Count));
        Assert.NotNull(stack.DeployApi.Repo.All.Single().StopRequestedAt);
    }
}
