using System.Net;
using Awid.Deploy;
using Awid.Deploy.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Awid.Tests.Deploy;

/// <summary>
/// AWID Deploy requires an active paid plan. What happens to deployments that are RUNNING when an account loses it (the Free plan, a canceled or expired subscription, a failed
/// renewal): <see cref="EligibilityEnforcer"/> warns on the deployment's timeline, waits the grace period (72 hours by default), then STOPS it - never deletes it - as the platform;
/// the owner may start it again once a paid plan is active. Anything the enforcer cannot be sure of (the Core down, a suspension, an answer it does not know) stops nothing.
/// </summary>
public sealed class EligibilityEnforcerTests
{
    private const string Id = "e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1";
    private static readonly TimeSpan Grace = TimeSpan.FromHours(72);

    private static async Task<EligibilityEnforcer.PassResult> PassAsync(DeployApp app)
    {
        // A new enforcer each time, as after a restart of the Deploy API: the grace period must come from the timeline, not from memory.
        var enforcer = new EligibilityEnforcer(app.App.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Options.Options.Create(app.Options), app.Clock,
            NullLogger<EligibilityEnforcer>.Instance);
        await using var scope = app.App.Services.CreateAsyncScope();
        return await enforcer.RunOnceAsync(scope.ServiceProvider, CancellationToken.None);
    }

    private static Deployment Seed(DeployApp app, string id = Id)
    {
        var row = DeployTestData.Row(id);
        row.Port = 8080; row.MemoryMb = 256; row.CpuCores = 0.25; row.DiskMb = 512; row.HealthCheckPath = "/health";
        row.EnvVarsJson = TestEnvironment.Stored(TestEnvironment.Shared, ("MODE", "prod"));
        app.Repo.Seed(row);
        return row;
    }

    private static List<DeploymentEvent> Events(DeployApp app, string type) => app.Events.All.Where(e => e.Type == type).ToList();

    [Fact]
    public void The_policy_is_on_by_default_with_a_72_hour_grace_period()
    {
        var options = new DeployOptions().Eligibility;
        Assert.True(options.Enabled);
        Assert.Equal(TimeSpan.FromHours(72), options.GracePeriod);
        Assert.Equal(TimeSpan.FromMinutes(10), options.Interval);
    }

    [Fact]
    public async Task An_account_with_a_paid_plan_is_left_alone()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Clock.Advance(TimeSpan.FromDays(30));

        Assert.Equal(new EligibilityEnforcer.PassResult(1, 0, 0, 0), await PassAsync(app));
        Assert.Empty(app.Events.All);
        Assert.Empty(app.Runtime.SuspendCalls);
    }

    [Theory]
    [InlineData(false, "no longer has an active Starter, Pro or Business plan")]   // Free, canceled, expired
    [InlineData(true, "The last payment for your plan did not go through")]       // past due
    public async Task Without_a_paid_plan_a_running_deployment_is_warned_then_stopped_after_the_grace_period_and_never_deleted(bool paymentDue, string why)
    {
        await using var app = DeployApp.Start();
        var row = Seed(app);
        if (paymentDue) app.Plan.PaymentDue = true; else app.Plan.None = true;

        // First sight: a warning on the timeline with the time of the stop; nothing is stopped.
        Assert.Equal(new EligibilityEnforcer.PassResult(1, 1, 0, 0), await PassAsync(app));
        var lapse = Assert.Single(Events(app, DeploymentEventTypes.AccessLapsed));
        Assert.Contains(why, lapse.Message);
        Assert.Contains($"until {(app.Clock.GetUtcNow() + Grace):yyyy-MM-dd HH:mm} UTC", lapse.Message);
        Assert.Contains("not deleted", lapse.Message);
        Assert.Equal(DeploymentActors.System, lapse.Actor);
        Assert.Null(app.Repo.All.Single().StopRequestedAt);

        // Within the grace period: still running, and the warning is not repeated.
        app.Clock.Advance(Grace - TimeSpan.FromMinutes(1));
        Assert.Equal(new EligibilityEnforcer.PassResult(1, 0, 0, 0), await PassAsync(app));
        Assert.Single(Events(app, DeploymentEventTypes.AccessLapsed));
        Assert.Empty(app.Runtime.SuspendCalls);

        // Past it: stopped by the platform. Suspended on the Runtime (its container removed, nothing deleted), recorded as a billing stop, everything kept.
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new EligibilityEnforcer.PassResult(1, 0, 0, 1), await PassAsync(app));
        var stopped = app.Repo.All.Single();
        Assert.Equal(Lifecycle.ByBilling, stopped.StoppedBy);
        Assert.NotNull(stopped.StopRequestedAt);
        Assert.Null(stopped.StoppedAt);                         // not deleted
        Assert.Equal(row.EnvVarsJson, stopped.EnvVarsJson);     // variables kept
        Assert.Equal([Id], app.Runtime.SuspendCalls);
        Assert.Empty(app.Runtime.StopCalls);                    // the destructive delete was never used
        Assert.Contains("Stopped by the platform", Assert.Single(Events(app, DeploymentEventTypes.StopRequested)).Message);

        // A stopped deployment is not touched again.
        app.Clock.Advance(TimeSpan.FromDays(10));
        Assert.Equal(new EligibilityEnforcer.PassResult(0, 0, 0, 0), await PassAsync(app));
    }

    [Fact]
    public async Task A_payment_before_the_deadline_closes_the_lapse_and_nothing_is_stopped()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Plan.PaymentDue = true;
        await PassAsync(app);

        app.Clock.Advance(TimeSpan.FromHours(30));
        app.Plan.PaymentDue = false;   // the retried payment went through
        Assert.Equal(new EligibilityEnforcer.PassResult(1, 0, 1, 0), await PassAsync(app));
        Assert.Contains("no longer going to be stopped", Assert.Single(Events(app, DeploymentEventTypes.AccessRestored)).Message);

        app.Clock.Advance(TimeSpan.FromDays(10));
        Assert.Equal(new EligibilityEnforcer.PassResult(1, 0, 0, 0), await PassAsync(app));
        Assert.Empty(app.Runtime.SuspendCalls);

        // A later lapse starts a NEW grace period: it is not cut short by the old one.
        app.Plan.None = true;
        Assert.Equal(new EligibilityEnforcer.PassResult(1, 1, 0, 0), await PassAsync(app));
        app.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, (await PassAsync(app)).Stopped);
    }

    [Fact]
    public async Task The_owner_starts_it_again_once_a_paid_plan_is_active_and_a_later_lapse_gets_a_full_grace_period()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Plan.None = true;
        await PassAsync(app);
        app.Clock.Advance(Grace);
        Assert.Equal(1, (await PassAsync(app)).Stopped);

        // Without a plan the owner cannot start it (the Deploy API asks the Core); with one, they can: a billing stop is not an administrator's.
        using (var refused = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/start")))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        app.Plan.None = false;
        using (var started = await app.Client.SendAsync(app.Request(HttpMethod.Post, $"/api/deploy/deployments/{Id}/start")))
            Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        Assert.Null(app.Repo.All.Single().StopRequestedAt);

        // Lapsing again later: the old lapse is closed by the start, so a new warning and a new full grace period.
        app.Clock.Advance(TimeSpan.FromDays(5));
        app.Plan.None = true;
        Assert.Equal(new EligibilityEnforcer.PassResult(1, 1, 0, 0), await PassAsync(app));
        app.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, (await PassAsync(app)).Stopped);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("suspended")]
    public async Task Nothing_is_stopped_on_an_answer_that_is_not_a_clear_no_paid_plan(string answer)
    {
        await using var app = DeployApp.Start();
        Seed(app);
        if (answer == "down") app.Plan.Down = true; else app.Plan.Suspended = true;

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(new EligibilityEnforcer.PassResult(1, 0, 0, 0), await PassAsync(app));
            app.Clock.Advance(Grace);
        }
        Assert.Empty(app.Events.All);
        Assert.Empty(app.Runtime.SuspendCalls);
        Assert.Null(app.Repo.All.Single().StopRequestedAt);
    }

    [Fact]
    public async Task Deployments_that_are_already_stopped_or_still_being_created_are_not_counted_or_touched()
    {
        await using var app = DeployApp.Start();
        var stopped = DeployTestData.Row("s1s1s1s1s1s1s1s1s1s1s1s1s1s1s1s1", DeploymentRepository.StatusStopped);
        stopped.StopRequestedAt = app.Clock.GetUtcNow(); stopped.StoppedBy = Lifecycle.ByOwner;
        app.Repo.Seed(stopped);
        var creating = DeployTestData.Row("c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1c1", DeploymentRepository.StatusStarting);
        creating.CreationCompletedAt = null;
        app.Repo.Seed(creating);
        app.Plan.None = true;

        Assert.Equal(new EligibilityEnforcer.PassResult(0, 0, 0, 0), await PassAsync(app));
        Assert.Empty(app.Events.All);
    }
}
