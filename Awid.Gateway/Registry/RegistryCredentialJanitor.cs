using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

/// <summary>
/// How the janitor is started. Like <see cref="RegistryAzureEndpoints"/> this is dependency injection only, never configuration: the production defaults run the janitor
/// whenever the registry is enabled; tests switch it off (to drive passes by hand) or shorten the start-up delay.
/// </summary>
public sealed record RegistryJanitorOptions
{
    public bool Run { get; init; } = true;

    /// <summary>A short delay so the HTTP server accepts connections first.</summary>
    public TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>What the operator status endpoint reports about the janitor.</summary>
public sealed class RegistryJanitorState
{
    private readonly object _lock = new();

    public DateTimeOffset? LastPassAt { get; private set; }

    public DateTimeOffset? LastReconcileAt { get; private set; }

    /// <summary>Resources found at the last reconcile whose database row was already closed (deleted by it).</summary>
    public int LastReconcileLeaked { get; private set; }

    /// <summary>Resources found at the last reconcile that have NO database row at all.</summary>
    public int LastReconcileUnknown { get; private set; }

    /// <summary>Rows per state and the pause flag as of the last janitor pass (what the metrics gauges report). Null before the first pass.</summary>
    public RegistrySnapshot? Snapshot { get; private set; }

    internal void Pass(DateTimeOffset at) { lock (_lock) LastPassAt = at; }

    internal void Observe(RegistrySnapshot snapshot) { lock (_lock) Snapshot = snapshot; }

    internal void Reconcile(DateTimeOffset at, int leaked, int unknown)
    {
        lock (_lock)
        {
            LastReconcileAt = at;
            LastReconcileLeaked = leaked;
            LastReconcileUnknown = unknown;
        }
    }
}

public sealed record RegistrySnapshot(RegistryCounts Counts, bool Paused, DateTimeOffset At);

/// <param name="Expired">Active rows retired because their password expired (plus grace).</param>
/// <param name="Abandoned">Pending rows retired because the issuing request died.</param>
/// <param name="Claimed">Revoking rows this pass took.</param>
/// <param name="Closed">Rows whose Azure resources are now gone.</param>
/// <param name="Failed">Rows whose cleanup failed this pass (they back off and are retried).</param>
/// <param name="StoppedEarly">Three rows in a row failed (Azure down, or the identity lost its role): the rest wait, instead of timing out one by one.</param>
public sealed record RegistryJanitorPass(int Expired, int Abandoned, int Claimed, int Closed, int Failed, bool StoppedEarly);

/// <param name="Listed">Tokens and scope maps of ours that Azure listed.</param>
/// <param name="LeakedDeleted">Resources whose row was already closed: deleted.</param>
/// <param name="Unknown">Resources with our name and no row at all.</param>
/// <param name="UnknownDeleted">Unknown resources deleted (only when <c>RemoveUnknownResources</c> is on).</param>
public sealed record RegistryReconcileResult(int Listed, int LeakedDeleted, int Unknown, int UnknownDeleted);

/// <summary>
/// Deletes the Azure tokens and scope maps of credentials that are no longer wanted, and is the reason no credential outlives its row.
///
/// <list type="bullet">
///   <item><b>Decisions come from the database, never from Azure.</b> Only a row in <c>revoking</c> is cleaned up. An <c>active</c> or <c>pending</c> row is never touched, so the
///   janitor cannot delete a credential that is in use; it only retires rows that have expired (plus a grace) or whose issuing request died.</item>
///   <item><b>Crash-safe, in order:</b> the token first, then the scope map, then <c>closed</c>; each step is recorded as it completes, so a crash resumes at the unfinished step.
///   A 404 counts as done. Everything is idempotent, so two Gateway instances (or a lapsed lease) never cause harm.</item>
///   <item><b>Bounded:</b> batches of 20, a deadline per row, exponential back-off per row (5 s up to 15 min), and an early stop when three rows in a row fail.</item>
///   <item><b>Reconcile</b> (every <c>ReconcileInterval</c>) lists what Azure holds and compares it with the table: our resources with a closed row are deleted; ours with no row
///   at all are logged at critical level and deleted only if <c>RemoveUnknownResources</c> is on; anything not named exactly like ours (other tokens, Azure's own
///   <c>_repositories_*</c> scope maps) is ignored; resources of rows still pending, active or revoking are left alone.</item>
/// </list>
/// A <see cref="RegistryJanitorSignal"/> nudge (after a revoke or a failed issuance) makes the next pass start at once.
/// </summary>
public sealed class RegistryCredentialJanitor(
    IServiceScopeFactory scopes,
    IRegistryIssuer issuer,
    RegistryJanitorSignal signal,
    RegistryJanitorState state,
    RegistryMetrics metrics,
    IOptions<GatewayOptions> options,
    RegistryJanitorOptions janitorOptions,
    TimeProvider clock,
    ILoggerFactory loggers) : BackgroundService
{
    public const int BatchSize = 20;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan RowDeadline = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan StuckAfter = TimeSpan.FromHours(1);
    private const int StopAfterConsecutiveFailures = 3;

    private readonly ILogger _log = loggers.CreateLogger(typeof(RegistryCredentialJanitor).FullName!);

    private RegistryOptions Settings => options.Value.Registry;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!janitorOptions.Run || !Settings.Enabled) return;

        try
        {
            await Task.Delay(janitorOptions.StartupDelay, stoppingToken);
            var nextReconcile = clock.GetUtcNow();
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                    if (clock.GetUtcNow() >= nextReconcile)
                    {
                        nextReconcile = clock.GetUtcNow() + Settings.ReconcileInterval;
                        await ReconcileAsync(stoppingToken);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The type only: an exception message can quote request content. The pass runs again at the next interval.
                    _log.LogError("A registry janitor pass failed ({ExceptionType}); it runs again at the next interval.", e.GetType().Name);
                }

                await signal.WaitAsync(Settings.JanitorInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    /// <summary>One pass: retire what has expired or been abandoned, then clean up what is revoking. Public so tests (and the operator tooling) can drive it.</summary>
    public async Task<RegistryJanitorPass> RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<RegistryCredentialStore>();
        var now = clock.GetUtcNow();

        var expired = await store.ExpireDueAsync(now, Settings.ExpiryGrace, cancellationToken);
        var abandoned = await store.AbandonStalePendingAsync(now, Settings.PendingTimeout, cancellationToken);
        metrics.Revoked(RegistryRevokeReasons.Expired, expired);
        metrics.Revoked(RegistryRevokeReasons.Abandoned, abandoned);
        if (expired + abandoned > 0)
            _log.LogInformation("Registry janitor retired {Expired} expired and {Abandoned} abandoned credentials.", expired, abandoned);

        var claimed = await store.ClaimDueAsync(now, BatchSize, Lease, cancellationToken);
        int closed = 0, failed = 0, consecutiveFailures = 0;
        var stoppedEarly = false;
        foreach (var row in claimed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row.RevokeRequestedAt is { } requested && now - requested > StuckAfter)
                _log.LogError("Registry credential {CredentialId} has been waiting {Hours:0.0} h for its Azure resources to be deleted (attempts: {Attempts}).",
                    row.Id, (now - requested).TotalHours, row.CleanupAttempts);

            if (await CleanUpAsync(store, row, cancellationToken))
            {
                metrics.Cleanup("closed");
                closed++;
                consecutiveFailures = 0;
                continue;
            }

            metrics.Cleanup("failed");
            failed++;
            if (++consecutiveFailures >= StopAfterConsecutiveFailures)
            {
                stoppedEarly = true;
                _log.LogWarning("Registry janitor stopped this pass after {Failures} consecutive failures; the remaining credentials keep their place and are retried.", consecutiveFailures);
                break;
            }
        }

        var finished = clock.GetUtcNow();
        state.Pass(finished);
        state.Observe(new RegistrySnapshot(await store.GetCountsAsync(finished, cancellationToken), (await store.GetSettingsAsync(cancellationToken)).IssuancePaused, finished));
        return new RegistryJanitorPass(expired, abandoned, claimed.Count, closed, failed, stoppedEarly);
    }

    /// <summary>Deletes the token, then the scope map, then closes the row. Returns true when the row is closed; false (after recording why) when a step failed.</summary>
    private async Task<bool> CleanUpAsync(RegistryCredentialStore store, RegistryCredential row, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(RowDeadline);

            if (row.TokenDeletedAt is null)
            {
                await issuer.DeleteTokenAsync(row.TokenName, deadline.Token);
                await store.RecordTokenDeletedAsync(row.Id, clock.GetUtcNow(), cancellationToken);
            }

            if (row.ScopeMapDeletedAt is null)
            {
                await issuer.DeleteScopeMapAsync(row.ScopeMapName, deadline.Token);
                await store.RecordScopeMapDeletedAsync(row.Id, clock.GetUtcNow(), cancellationToken);
            }

            return await store.CloseAsync(row.Id, clock.GetUtcNow(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // RegistryIssuerException messages are safe by construction (operation, status, short code). Anything else: the type only.
            var reason = e is RegistryIssuerException ? e.Message : e is OperationCanceledException ? "the row's deadline passed" : $"unexpected {e.GetType().Name}";
            await store.RecordCleanupFailureAsync(row.Id, reason, clock.GetUtcNow(), CancellationToken.None);
            _log.LogWarning("Registry credential {CredentialId}: cleanup failed (attempt {Attempt}): {Reason}", row.Id, row.CleanupAttempts + 1, reason);
            return false;
        }
    }

    /// <summary>
    /// Compares Azure with the table. See the class comment for the rules; in short, it deletes resources whose row is closed, reports (and by default keeps)
    /// resources with no row, and never touches the resources of a row that is pending, active or revoking.
    /// </summary>
    public async Task<RegistryReconcileResult> ReconcileAsync(CancellationToken cancellationToken)
    {
        var tokens = (await issuer.ListTokenNamesAsync(cancellationToken)).Where(RegistryNaming.IsOurToken).ToList();
        var scopeMaps = (await issuer.ListScopeMapNamesAsync(cancellationToken)).Where(RegistryNaming.IsOurScopeMap).ToList();

        var ids = tokens.Select(t => RegistryNaming.CredentialIdOfToken(t)!.Value).Concat(scopeMaps.Select(s => RegistryNaming.CredentialIdOfScopeMap(s)!.Value)).Distinct().ToList();
        await using var scope = scopes.CreateAsyncScope();
        var states = await scope.ServiceProvider.GetRequiredService<RegistryCredentialStore>().GetStatesAsync(ids, cancellationToken);

        int leaked = 0, unknown = 0, unknownDeleted = 0;
        async Task<bool> HandleAsync(string name, Guid id, Func<string, CancellationToken, Task> delete)
        {
            if (!states.TryGetValue(id, out var rowState))
            {
                unknown++;
                _log.LogCritical("Azure holds {ResourceName}, which has no registry credential row. {Action}", name,
                    Settings.RemoveUnknownResources ? "Deleting it (RemoveUnknownResources is on)." : "Leaving it for an operator (RemoveUnknownResources is off).");
                if (!Settings.RemoveUnknownResources) return false;
                await delete(name, cancellationToken);
                unknownDeleted++;
                return true;
            }

            if (rowState != RegistryCredentialStates.Closed) return false;   // pending, active or revoking: its row owns it
            _log.LogWarning("Azure still holds {ResourceName} although its credential is closed; deleting it.", name);
            await delete(name, cancellationToken);
            leaked++;
            return true;
        }

        foreach (var token in tokens) await HandleAsync(token, RegistryNaming.CredentialIdOfToken(token)!.Value, issuer.DeleteTokenAsync);
        foreach (var scopeMap in scopeMaps) await HandleAsync(scopeMap, RegistryNaming.CredentialIdOfScopeMap(scopeMap)!.Value, issuer.DeleteScopeMapAsync);

        metrics.ReconcileFinding("leaked_deleted", leaked);
        metrics.ReconcileFinding("unknown", unknown);
        state.Reconcile(clock.GetUtcNow(), leaked, unknown);
        return new RegistryReconcileResult(tokens.Count + scopeMaps.Count, leaked, unknown, unknownDeleted);
    }
}
