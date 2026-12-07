using Awid.Deploy.Data;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// AWID Deploy requires an active Starter, Pro or Business subscription (the Core's entitlement resolver decides). Creations, starts, restarts, updates and environment changes are
/// refused at once without one; this service handles what is ALREADY RUNNING: every <see cref="EligibilityOptions.Interval"/> it asks the Core about each account that has running
/// deployments, and
/// <list type="bullet">
/// <item>the Core ANSWERS "no paid plan" (<c>none</c>) or "renewal payment failed" (<c>payment_due</c>): each running deployment gets an <see cref="DeploymentEventTypes.AccessLapsed"/>
/// event (once) saying when it will be stopped, and is STOPPED - never deleted - once <see cref="EligibilityOptions.GracePeriod"/> has passed since that event. The stop is recorded as
/// the platform's (<see cref="Lifecycle.ByBilling"/>): the owner may start it again as soon as a paid plan is active;</item>
/// <item>the Core answers with a paid plan: a lapse that is still open is closed with <see cref="DeploymentEventTypes.AccessRestored"/> and nothing else happens;</item>
/// <item>the account is suspended: left to the administrators (a suspension has its own stop), nothing is done here;</item>
/// <item>the Core cannot be asked, or answers anything else: NOTHING is done for that account (a lookup that fails never stops anything).</item>
/// </list>
/// The grace period is measured from the deployment's own lapse event, which is append-only and survives restarts, so a restart of this service never shortens it.
/// </summary>
public sealed class EligibilityEnforcer(IServiceScopeFactory scopeFactory, IOptions<DeployOptions> options, TimeProvider time, ILogger<EligibilityEnforcer> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(30);
    // A lapse is closed by a restore, and also by a later start or creation (both need a paid plan): a deployment stopped for a lapse and started again after a payment starts afresh.
    private static readonly string[] LapseEvents = [DeploymentEventTypes.AccessLapsed, DeploymentEventTypes.AccessRestored, DeploymentEventTypes.Started, DeploymentEventTypes.Created];

    /// <summary>What one pass did: accounts checked, lapses opened, lapses closed, deployments stopped.</summary>
    public sealed record PassResult(int Accounts, int Lapsed, int Restored, int Stopped);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value.Eligibility;
        if (!settings.Enabled)
        {
            logger.LogWarning("Deploy:Eligibility:Enabled is false: running deployments of accounts without a paid plan are NOT stopped (creations and starts are still refused).");
            return;
        }
        try { await Task.Delay(InitialDelay, time, stoppingToken); } catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(settings.Interval, time);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await RunOnceAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "The check of accounts without a paid plan failed; it is tried again at the next interval."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One pass over every account with running deployments (see the class). Public for tests.</summary>
    public async Task<PassResult> RunOnceAsync(IServiceProvider services, CancellationToken ct)
    {
        var repo = services.GetRequiredService<IDeploymentRepository>();
        var core = services.GetRequiredService<CoreApiClient>();
        var events = services.GetRequiredService<IDeploymentEventStore>();
        var history = services.GetRequiredService<DeploymentHistory>();
        var lifecycle = services.GetRequiredService<DeploymentLifecycle>();
        var grace = options.Value.Eligibility.GracePeriod;

        // Running, or meant to run: not deleted, not stopped by anyone, not in the middle of an update (an update finishes first; the next pass sees the result).
        var running = (await repo.GetAllActiveAsync(ct)).Where(d => d.StopRequestedAt is null && d.UpdateStartedAt is null && d.CreationCompletedAt is not null).ToList();
        int lapsed = 0, restored = 0, stopped = 0;
        foreach (var account in running.GroupBy(d => d.UserId))
        {
            string? access;
            bool entitled;
            try
            {
                var (entitlements, answer) = await core.GetEntitlementsWithAccessAsync(account.Key, ct);
                entitled = entitlements is not null;
                access = answer;
            }
            catch (Exception ex) when (ex is CoreApiException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogWarning("The plan of user {UserId} could not be checked ({Reason}); none of their deployments is stopped for it now.", account.Key, ex.Message);
                continue;
            }

            foreach (var deployment in account)
            {
                var open = await OpenLapseAsync(events, deployment.DeploymentId, ct);
                if (entitled)
                {
                    if (open is not null)
                    {
                        await history.RecordAsync(deployment, DeploymentEventTypes.AccessRestored, DeploymentActors.System, "A paid plan is active again: this deployment is no longer going to be stopped.");
                        restored++;
                    }
                    continue;
                }
                if (access is not ("none" or "payment_due")) continue;   // suspended (the administrators' business), or an answer this build does not know: never stop on a guess

                var now = time.GetUtcNow();
                if (open is null)
                {
                    var deadline = now + grace;
                    await history.RecordAsync(deployment, DeploymentEventTypes.AccessLapsed, DeploymentActors.System, (access == "payment_due"
                        ? "The last payment for your plan did not go through. "
                        : "Your account no longer has an active Starter, Pro or Business plan, which AWID Deploy requires. ")
                        + $"This deployment keeps running until {deadline:yyyy-MM-dd HH:mm} UTC, then it is stopped (not deleted: its settings, variables and address are kept). "
                        + "It is not stopped if a paid plan is active again before then.");
                    lapsed++;
                    continue;
                }

                if (now - open.CreatedAt < grace) continue;
                var result = await lifecycle.StopAsync(deployment.DeploymentId, ownerId: null, DeploymentActors.System, ct, Lifecycle.ByBilling,
                    "Stopped by the platform: the account has had no active paid plan for the grace period. Nothing was deleted; start it again once a paid plan is active.");
                if (result.Kind is LifecycleKind.Stopped or LifecycleKind.StopPending)
                {
                    stopped++;
                    logger.LogInformation("Deployment {DeploymentId} of user {UserId} was stopped: no active paid plan since {Since:u}.", deployment.DeploymentId, deployment.UserId, open.CreatedAt);
                }
            }
        }
        return new PassResult(running.Select(d => d.UserId).Distinct().Count(), lapsed, restored, stopped);
    }

    /// <summary>The deployment's open lapse: its latest lapse event, when no restore, start or creation came after it; null otherwise.</summary>
    private static async Task<DeploymentEvent?> OpenLapseAsync(IDeploymentEventStore events, string deploymentId, CancellationToken ct)
    {
        var latest = await events.ListAsync(new DeploymentEventQuery { DeploymentId = deploymentId, Types = LapseEvents, Limit = 1 }, ct);
        return latest.FirstOrDefault() is { Type: DeploymentEventTypes.AccessLapsed } lapse ? lapse : null;
    }
}
