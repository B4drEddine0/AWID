using Awid.Deploy;
using Awid.Deploy.Data;

namespace Awid.Tests.Deploy;

/// <summary>The in-memory custom domain store the Deploy API tests use; the same rules as <see cref="DomainRepository"/> (one verified owner per name, the allowance).</summary>
internal sealed class FakeDomainRepository : IDomainRepository
{
    private readonly object _sync = new();
    private readonly List<CustomDomain> _all = [];

    public IReadOnlyList<CustomDomain> All { get { lock (_sync) return _all.Select(Copy).ToList(); } }

    private static CustomDomain Copy(CustomDomain d) => new()
    {
        Id = d.Id, DeploymentId = d.DeploymentId, UserId = d.UserId, Hostname = d.Hostname, VerificationToken = d.VerificationToken, Status = d.Status,
        CreatedAt = d.CreatedAt, VerifiedAt = d.VerifiedAt, ActivatedAt = d.ActivatedAt, RemovedAt = d.RemovedAt, RemovedReason = d.RemovedReason,
        LastCheckedAt = d.LastCheckedAt, LastError = d.LastError, OwnershipConfirmedAt = d.OwnershipConfirmedAt, RoutingConfirmedAt = d.RoutingConfirmedAt,
        CertificateStatus = d.CertificateStatus, CertificateNotAfter = d.CertificateNotAfter, CertificateCheckedAt = d.CertificateCheckedAt, CertificateDetail = d.CertificateDetail,
        OwnershipLostSince = d.OwnershipLostSince, Suspension = d.Suspension, SuspendedAt = d.SuspendedAt,
    };

    /// <summary>Changes a stored claim directly (a test's setup, as if an earlier version of the state had been saved).</summary>
    public void Mutate(Guid id, Action<CustomDomain> change) { lock (_sync) change(_all.Single(x => x.Id == id)); }

    /// <summary>Makes a claim look older (the tests of expiry and grace periods).</summary>
    public void Age(Guid id, TimeSpan by)
    {
        lock (_sync)
        {
            var d = _all.Single(x => x.Id == id);
            d.CreatedAt -= by;
            if (d.LastCheckedAt is { } c) d.LastCheckedAt = c - by;
            if (d.OwnershipConfirmedAt is { } o) d.OwnershipConfirmedAt = o - by;
            if (d.RoutingConfirmedAt is { } r) d.RoutingConfirmedAt = r - by;
            if (d.VerifiedAt is { } v) d.VerifiedAt = v - by;
            if (d.ActivatedAt is { } a) d.ActivatedAt = a - by;
            if (d.CertificateCheckedAt is { } k) d.CertificateCheckedAt = k - by;
            if (d.OwnershipLostSince is { } l) d.OwnershipLostSince = l - by;
        }
    }

    public Task<CustomDomain?> GetAsync(Guid id, CancellationToken ct) { lock (_sync) return Task.FromResult(_all.Where(d => d.Id == id).Select(Copy).FirstOrDefault()); }

    public Task<List<CustomDomain>> ListForDeploymentAsync(string deploymentId, CancellationToken ct)
    { lock (_sync) return Task.FromResult(_all.Where(d => d.DeploymentId == deploymentId && d.RemovedAt == null).OrderBy(d => d.CreatedAt).Select(Copy).ToList()); }

    public Task<List<CustomDomain>> ListOpenAsync(CancellationToken ct) { lock (_sync) return Task.FromResult(_all.Where(d => d.RemovedAt == null).OrderBy(d => d.CreatedAt).Select(Copy).ToList()); }

    public Task<List<CustomDomain>> ListOpenByHostnameAsync(string hostname, CancellationToken ct)
    { lock (_sync) return Task.FromResult(_all.Where(d => d.Hostname == hostname && d.RemovedAt == null).OrderBy(d => d.CreatedAt).Select(Copy).ToList()); }

    public Task<int> CountOpenForUserAsync(Guid userId, CancellationToken ct) { lock (_sync) return Task.FromResult(_all.Count(d => d.UserId == userId && d.RemovedAt == null)); }

    public Task<DomainClaimOutcome> TryClaimAsync(CustomDomain claim, int maxDomains, CancellationToken ct)
    {
        lock (_sync)
        {
            if (_all.Any(d => d.Hostname == claim.Hostname && d.RemovedAt == null && d.VerifiedAt != null)) return Task.FromResult(DomainClaimOutcome.VerifiedElsewhere);
            if (_all.Any(d => d.UserId == claim.UserId && d.Hostname == claim.Hostname && d.RemovedAt == null)) return Task.FromResult(DomainClaimOutcome.AlreadyClaimedByYou);
            if (_all.Count(d => d.UserId == claim.UserId && d.RemovedAt == null) >= maxDomains) return Task.FromResult(DomainClaimOutcome.LimitReached);
            _all.Add(Copy(claim));
            return Task.FromResult(DomainClaimOutcome.Claimed);
        }
    }

    public Task<bool> TryMarkVerifiedAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(x => x.Id == id && x.RemovedAt == null);
            if (d is null) return Task.FromResult(false);
            if (d.VerifiedAt is not null) return Task.FromResult(true);
            if (_all.Any(o => o.Id != id && o.Hostname == d.Hostname && o.RemovedAt == null && o.VerifiedAt != null)) return Task.FromResult(false);
            d.VerifiedAt = at; d.OwnershipConfirmedAt = at; d.OwnershipLostSince = null; d.Status = CustomDomainStatuses.Verified; d.LastError = null;
            return Task.FromResult(true);
        }
    }

    public Task SaveStateAsync(CustomDomain x, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(y => y.Id == x.Id && y.RemovedAt == null);
            if (d is null) return Task.CompletedTask;
            d.Status = x.Status; d.ActivatedAt = x.ActivatedAt; d.LastCheckedAt = x.LastCheckedAt; d.LastError = CustomDomainRules.Bound(x.LastError, CustomDomainRules.MaxLastError);
            d.OwnershipConfirmedAt = x.OwnershipConfirmedAt; d.OwnershipLostSince = x.OwnershipLostSince; d.RoutingConfirmedAt = x.RoutingConfirmedAt; d.CertificateStatus = x.CertificateStatus;
            d.CertificateNotAfter = x.CertificateNotAfter; d.CertificateCheckedAt = x.CertificateCheckedAt;
            d.CertificateDetail = CustomDomainRules.Bound(x.CertificateDetail, CustomDomainRules.MaxCertificateDetail);
            return Task.CompletedTask;
        }
    }

    public Task<bool> RemoveAsync(Guid id, string reason, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(d => d.Id == id && d.RemovedAt == null);
            if (d is null) return Task.FromResult(false);
            d.RemovedAt = at; d.RemovedReason = CustomDomainRules.Bound(reason, CustomDomainRules.MaxRemovedReason);
            return Task.FromResult(true);
        }
    }

    public Task<List<CustomDomain>> RemoveForDeploymentAsync(string deploymentId, string reason, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            var open = _all.Where(d => d.DeploymentId == deploymentId && d.RemovedAt == null).ToList();
            var before = open.Select(Copy).ToList();
            foreach (var d in open) { d.RemovedAt = at; d.RemovedReason = reason; }
            return Task.FromResult(before);
        }
    }

    public Task<List<SuspensionChange>> ApplyAllowanceAsync(Guid userId, int max, string reason, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            var changes = CustomDomainRules.AllowanceChanges(_all.Where(d => d.UserId == userId && d.RemovedAt == null).Select(Copy).ToList(), max, reason);
            foreach (var c in changes)
            {
                var d = _all.Single(x => x.Id == c.Id);
                d.Suspension = c.After; d.SuspendedAt = c.After is null ? null : at;
            }
            return Task.FromResult(changes);
        }
    }

    public Task<bool> SuspendByOwnerAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(x => x.Id == id && x.RemovedAt == null);
            if (d is null) return Task.FromResult(false);
            d.Suspension = CustomDomainSuspensions.Owner; d.SuspendedAt = at;
            return Task.FromResult(true);
        }
    }

    public Task<ResumeOutcome> TryResumeAsync(Guid id, int max, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(x => x.Id == id && x.RemovedAt == null);
            if (d is null) return Task.FromResult(ResumeOutcome.NotFound);
            if (d.Suspension is null) return Task.FromResult(ResumeOutcome.NotSuspended);
            if (_all.Count(x => x.UserId == d.UserId && x.RemovedAt == null && x.Suspension == null) >= max) return Task.FromResult(ResumeOutcome.LimitReached);
            d.Suspension = null; d.SuspendedAt = null;
            return Task.FromResult(ResumeOutcome.Resumed);
        }
    }

    public Task<List<string>> ListDeploymentIdsWithDomainsAsync(DateTimeOffset removedSince, CancellationToken ct)
    { lock (_sync) return Task.FromResult(_all.Where(d => d.RemovedAt == null || d.RemovedAt >= removedSince).Select(d => d.DeploymentId).Distinct().ToList()); }
}

/// <summary>
/// Public DNS as the tests set it. A name with no records set answers NXDOMAIN; <see cref="Fail"/> makes a name's lookups fail (a resolver error).
/// <see cref="Point"/> and <see cref="Txt"/> set the usual records; CNAMEs are followed like a resolver does (the chain and the final addresses are returned).
/// </summary>
internal sealed class FakeDns : IDnsLookup
{
    public const string AwidIPv4 = "192.0.2.10";   // documentation address standing in for the Deploy VM's public one

    private readonly object _sync = new();
    private readonly Dictionary<(string Name, string Type), List<string>> _records = new();
    private readonly HashSet<string> _failing = new(StringComparer.OrdinalIgnoreCase);
    public int Queries { get; private set; }

    public FakeDns Set(string name, string type, params string[] data) { lock (_sync) _records[(name.ToLowerInvariant(), type)] = [.. data]; return this; }
    public FakeDns Clear(string name, string type) { lock (_sync) _records.Remove((name.ToLowerInvariant(), type)); return this; }
    public FakeDns Fail(string name) { lock (_sync) _failing.Add(name); return this; }
    public FakeDns Heal(string name) { lock (_sync) _failing.Remove(name); return this; }

    /// <summary>The ownership TXT record of a claim.</summary>
    public FakeDns Txt(CustomDomain d) => Set(CustomDomainRules.TxtName(d.Hostname), "TXT", CustomDomainRules.TxtValue(d.VerificationToken));

    /// <summary>A CNAME from <paramref name="hostname"/> to <paramref name="target"/>, which resolves to AWID.</summary>
    public FakeDns Cname(string hostname, string target, string ip = AwidIPv4) => Set(hostname, "CNAME", target).Set(target, "A", ip);

    public Task<DnsAnswer> QueryAsync(string name, string type, CancellationToken ct)
    {
        lock (_sync)
        {
            Queries++;
            name = name.ToLowerInvariant();
            if (_failing.Contains(name)) return Task.FromResult(DnsAnswer.Failed("SERVFAIL"));
            var records = new List<DnsRecord>();
            var current = name;
            for (var hop = 0; hop < 8; hop++)
            {
                if (_records.TryGetValue((current, type), out var direct)) { records.AddRange(direct.Select(v => new DnsRecord(current, type, v))); break; }
                if (type != "CNAME" && _records.TryGetValue((current, "CNAME"), out var cname) && cname.Count > 0)
                {
                    records.Add(new DnsRecord(current, "CNAME", cname[0]));
                    current = cname[0];
                    continue;
                }
                break;
            }
            var exists = records.Count > 0 || _records.Keys.Any(k => k.Name == name);
            return Task.FromResult(new DnsAnswer(true, exists, records));
        }
    }
}
