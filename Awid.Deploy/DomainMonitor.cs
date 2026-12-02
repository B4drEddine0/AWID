using Awid.Deploy.Data;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// Keeps custom domains true to DNS and to the plans without anybody pressing a button. Each pass: applies every affected user's CURRENT plan (suspending domains
/// beyond it, resuming those it allows again; a user whose plan cannot be read gets no new activation this pass), checks claims that are not served yet (so a
/// domain connects by itself once its records propagate), re-checks served and suspended ones (ownership and routing; a missing ownership record is re-checked
/// every few minutes, takes the name off the route after a day and releases it after a few), follows the certificate until it is issued and while it nears its
/// end, removes claims that were never verified, releases the names of deleted deployments, and sends every affected deployment's list of active names to the
/// Runtime Manager again (which renews the Runtime Manager's lease on them and restores them after a Runtime Manager or Caddy restart). One pass per
/// <see cref="CustomDomainOptions.MonitorInterval"/>. While custom domains are OFF it checks nothing and instead takes every connected name off its route once
/// (<see cref="WithdrawAsync"/>): a name that is no longer re-checked must not stay served. The claims are kept, so switching the feature on again serves them again.
/// </summary>
public sealed class DomainMonitor(IServiceScopeFactory scopes, IOptions<DeployOptions> options, ILogger<DomainMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.CustomDomains.MonitorInterval);
        var withdrawn = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (!options.Value.CustomDomains.Available)
                {
                    await WithdrawAsync(scope.ServiceProvider, withdrawn, stoppingToken);
                    continue;
                }
                withdrawn.Clear();
                await RunOnceAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Custom domain monitor pass failed; retried at the next interval");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// While the feature is off: sends an EMPTY list of names for every deployment that has a connected domain and is not in <paramref name="done"/> yet, and adds it
    /// there once the Runtime Manager accepted it (a failure is retried at the next pass). Sends nothing when no domain is connected, so a platform that never used
    /// custom domains, or an older Runtime Manager, sees no call at all.
    /// </summary>
    public static async Task WithdrawAsync(IServiceProvider services, ISet<string> done, CancellationToken ct)
    {
        var domains = services.GetRequiredService<IDomainRepository>();
        var runtime = services.GetRequiredService<IRuntimeClient>();
        var log = services.GetRequiredService<ILogger<DomainMonitor>>();
        foreach (var id in (await domains.ListOpenAsync(ct)).Where(d => d.Status == CustomDomainStatuses.Active).Select(d => d.DeploymentId).Distinct())
        {
            if (done.Contains(id)) continue;
            try
            {
                await runtime.SetHostnamesAsync(id, [], ct);
                done.Add(id);
                log.LogInformation("Custom domains are off: the custom host names of {DeploymentId} were taken off its route", id);
            }
            catch (Exception ex) when (ex is RuntimeException or HttpRequestException)
            {
                log.LogWarning(ex, "Custom domains are off, but the custom host names of {DeploymentId} could not be taken off its route yet; retried", id);
            }
        }
    }

    /// <summary>One pass. Public so the tests can run it without waiting.</summary>
    public static async Task RunOnceAsync(IServiceProvider services, CancellationToken ct)
    {
        var domains = services.GetRequiredService<IDomainRepository>();
        var deployments = services.GetRequiredService<IDeploymentRepository>();
        var service = services.GetRequiredService<DomainService>();
        var o = services.GetRequiredService<IOptions<DeployOptions>>().Value.CustomDomains;
        var history = services.GetRequiredService<DeploymentHistory>();
        var time = services.GetRequiredService<TimeProvider>();
        var log = services.GetRequiredService<ILogger<DomainMonitor>>();

        // 1. Claims of deleted deployments are released (normally already done by the deletion itself).
        var live = new Dictionary<string, Deployment>(StringComparer.Ordinal);
        foreach (var group in (await domains.ListOpenAsync(ct)).GroupBy(d => d.DeploymentId))
        {
            var deployment = await deployments.GetAsync(group.Key, ct);
            if (deployment is null || deployment.StoppedAt is not null)
            {
                var released = await domains.RemoveForDeploymentAsync(group.Key, "deployment deleted", time.GetUtcNow(), ct);
                if (deployment is not null)
                    foreach (var r in released)
                        await history.RecordAsync(deployment, DeploymentEventTypes.DomainRemoved, DeploymentActors.System, $"Custom domain {r.Hostname} released: the deployment was deleted.");
                continue;
            }
            live[group.Key] = deployment;
        }

        // 2. Every affected user's current plan. A user whose plan cannot be read keeps what they have, and gets no new activation in this pass.
        var planKnown = new HashSet<Guid>();
        foreach (var userId in live.Values.Select(d => d.UserId).Distinct())
        {
            try { if (await service.EnforcePlanAsync(userId, ct) == PlanCheck.Applied) planKnown.Add(userId); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Applying the plan of user {UserId} to their custom domains failed", userId); }
        }

        // 3. DNS checks and certificates.
        foreach (var d in await domains.ListOpenAsync(ct))
        {
            if (!live.TryGetValue(d.DeploymentId, out var deployment)) continue;
            var now = time.GetUtcNow();
            try
            {
                if (d.VerifiedAt is null && now - d.CreatedAt > o.PendingExpiry)
                {
                    if (await domains.RemoveAsync(d.Id, "not verified in time", now, ct))
                        await history.RecordAsync(deployment, DeploymentEventTypes.DomainRemoved, DeploymentActors.System,
                            $"Custom domain {d.Hostname} removed: it was not verified within {o.PendingExpiry.TotalDays:0} days.");
                    continue;
                }

                // A missing ownership record is followed closely (it decides when the name stops being served); a served or suspended name hourly; the rest often.
                var due = d.OwnershipLostSince is not null ? o.PendingRecheckInterval
                    : d.Status is CustomDomainStatuses.Active or CustomDomainStatuses.Suspended ? o.ActiveRecheckInterval
                    : o.PendingRecheckInterval;
                var current = d;
                if (d.LastCheckedAt is null || now - d.LastCheckedAt >= due)
                    current = await service.CheckAsync(d.Id, deployment, DeploymentActors.System, mayActivate: planKnown.Contains(d.UserId), ct);
                if (current is null || current.Status != CustomDomainStatuses.Active) continue;

                if (service.CertificateDue(current, time.GetUtcNow()))
                    await service.RefreshCertificateAsync(current.Id, current.DeploymentId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Checking custom domain {Hostname} failed", d.Hostname);
            }
        }

        // 4. Every deployment with a domain, or one removed in the last week: its current list of active names, again (idempotent; renews the Runtime Manager's
        // lease, restores routes after restarts and finishes a removal the Runtime Manager did not confirm).
        foreach (var id in await domains.ListDeploymentIdsWithDomainsAsync(time.GetUtcNow() - TimeSpan.FromDays(7), ct))
        {
            var deployment = live.TryGetValue(id, out var known) ? known : await deployments.GetAsync(id, ct);
            if (deployment is null || deployment.StoppedAt is not null) continue;
            await service.PushAsync(id, ct);
        }
    }
}
