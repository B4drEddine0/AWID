using System.Diagnostics.Metrics;
using Awid.ControlPlane.Registry;

namespace Awid.Gateway.Registry;

/// <summary>
/// Registry instruments, in the same meter as the tunnel metrics (read them with <c>dotnet-counters monitor Awid.Gateway</c> or any OpenTelemetry exporter). There is no
/// exporter in the Gateway, so alerting comes from these plus the operator status endpoint and the structured logs. No instrument ever carries a user id, a credential id
/// or a name: the tags are fixed vocabularies (an outcome, a reason, a state).
///
/// <list type="bullet">
///   <item><c>awid.registry.issuance</c> (counter, tag <c>outcome</c>): every issuance request by how it ended (issued, conflict, rate_limited, capacity, paused, access_required,
///   email_not_verified, unavailable, error, client_gone). Conflicts, rate limits and capacity rejections are the signals of abuse or of a stuck client.</item>
///   <item><c>awid.registry.revocations</c> (counter, tag <c>reason</c>): credentials leaving pending/active, by why (revoked_by_user, expired, operator, failed, abandoned).</item>
///   <item><c>awid.registry.cleanups</c> (counter, tag <c>result</c>): janitor cleanups, closed or failed.</item>
///   <item><c>awid.registry.reconcile</c> (counter, tag <c>finding</c>): what reconciliation found in Azure (leaked_deleted, unknown).</item>
///   <item><c>awid.registry.credentials</c> (gauge, tag <c>state</c>): rows per state as of the janitor's last pass; <c>live</c> in Azure is everything except <c>closed</c>.</item>
///   <item><c>awid.registry.revoking.oldest_age</c> (gauge, seconds): how long the longest-waiting revoking row has waited. Growing means the janitor is not keeping up or Azure is failing.</item>
///   <item><c>awid.registry.paused</c> (gauge, 0 or 1): the operator's pause flag as of the last pass.</item>
/// </list>
/// </summary>
public sealed class RegistryMetrics
{
    public const string MeterName = "Awid.Gateway";

    private readonly Counter<long> _issuance;
    private readonly Counter<long> _revocations;
    private readonly Counter<long> _cleanups;
    private readonly Counter<long> _reconcile;

    public RegistryMetrics(IMeterFactory meterFactory, RegistryJanitorState state)
    {
        var meter = meterFactory.Create(MeterName);
        _issuance = meter.CreateCounter<long>("awid.registry.issuance", description: "Registry credential requests, by outcome.");
        _revocations = meter.CreateCounter<long>("awid.registry.revocations", description: "Registry credentials revoked, by reason.");
        _cleanups = meter.CreateCounter<long>("awid.registry.cleanups", description: "Janitor cleanups of Azure token/scope-map pairs, by result.");
        _reconcile = meter.CreateCounter<long>("awid.registry.reconcile", description: "What reconciliation found in Azure, by kind of finding.");
        meter.CreateObservableGauge("awid.registry.credentials", () =>
        {
            var snapshot = state.Snapshot;
            return snapshot is null
                ? Array.Empty<Measurement<int>>()
                : new[]
                {
                    new Measurement<int>(snapshot.Counts.Pending, new KeyValuePair<string, object?>("state", RegistryCredentialStates.Pending)),
                    new Measurement<int>(snapshot.Counts.Active, new KeyValuePair<string, object?>("state", RegistryCredentialStates.Active)),
                    new Measurement<int>(snapshot.Counts.Revoking, new KeyValuePair<string, object?>("state", RegistryCredentialStates.Revoking)),
                    new Measurement<int>(snapshot.Counts.Closed, new KeyValuePair<string, object?>("state", RegistryCredentialStates.Closed)),
                };
        }, description: "Registry credential rows by state as of the last janitor pass. Live in Azure = everything except closed.");
        meter.CreateObservableGauge("awid.registry.revoking.oldest_age", () => state.Snapshot?.Counts.OldestRevoking?.TotalSeconds ?? 0, unit: "s",
            description: "Seconds the longest-waiting revoking credential has waited for its Azure resources to be deleted.");
        meter.CreateObservableGauge("awid.registry.paused", () => state.Snapshot?.Paused == true ? 1 : 0, description: "1 while the operator has paused issuance.");
    }

    public void Issuance(string outcome) => _issuance.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Revoked(string reason, int count = 1)
    {
        if (count > 0) _revocations.Add(count, new KeyValuePair<string, object?>("reason", reason));
    }

    public void Cleanup(string result) => _cleanups.Add(1, new KeyValuePair<string, object?>("result", result));

    public void ReconcileFinding(string finding, int count)
    {
        if (count > 0) _reconcile.Add(count, new KeyValuePair<string, object?>("finding", finding));
    }

    /// <summary>The metric vocabulary for an issuance outcome.</summary>
    public static string OutcomeName(RegistryIssueStatus status) => status switch
    {
        RegistryIssueStatus.Issued => "issued",
        RegistryIssueStatus.EmailNotVerified => "email_not_verified",
        RegistryIssueStatus.AccessRequired => "access_required",
        RegistryIssueStatus.Paused => "paused",
        RegistryIssueStatus.ActiveCredential => "conflict",
        RegistryIssueStatus.RateLimited => "rate_limited",
        RegistryIssueStatus.AtCapacity => "capacity",
        RegistryIssueStatus.Unavailable => "unavailable",
        RegistryIssueStatus.ClientGone => "client_gone",
        _ => "error",
    };
}
