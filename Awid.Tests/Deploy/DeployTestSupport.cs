using System.Net;
using System.Security.Cryptography;
using System.Text;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Deploy;

/// <summary>A clock a test moves by hand.</summary>
internal sealed class FakeClock(DateTimeOffset? start = null) : TimeProvider
{
    private DateTimeOffset _now = start ?? new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>The Deploy database in memory, with the same semantics as <see cref="DeploymentRepository"/> (idempotent writes, StoppedAt set once).</summary>
internal sealed class FakeDeploymentRepository : IDeploymentRepository
{
    private readonly object _sync = new();
    private readonly List<Deployment> _all = [];

    /// <summary>Called before every write; a test throws from it to simulate the database failing.</summary>
    public Action<string>? OnWrite { get; set; }

    public void Seed(Deployment d) { lock (_sync) _all.Add(d); }

    public IReadOnlyList<Deployment> All { get { lock (_sync) return [.. _all]; } }

    public Deployment? Find(string id) { lock (_sync) return _all.FirstOrDefault(d => d.DeploymentId == id); }

    public Task<Deployment?> GetAsync(string deploymentId, CancellationToken ct) { lock (_sync) return Task.FromResult(_all.FirstOrDefault(d => d.DeploymentId == deploymentId)); }

    public Task<List<Deployment>> GetForUserAsync(Guid userId, CancellationToken ct) { lock (_sync) return Task.FromResult(_all.Where(d => d.UserId == userId && d.StoppedAt == null).ToList()); }

    public Task<List<Deployment>> GetAllActiveAsync(CancellationToken ct) { lock (_sync) return Task.FromResult(_all.Where(d => d.StoppedAt == null).ToList()); }

    public Task<List<Deployment>> GetPendingDeletionsAsync(int limit, CancellationToken ct)
    {
        lock (_sync) return Task.FromResult(_all.Where(d => d.StoppedAt != null && d.DeleteConfirmedAt == null).OrderBy(d => d.StoppedAt).Take(limit).ToList());
    }

    public Task<List<Deployment>> GetByIdsAsync(IReadOnlyCollection<string> deploymentIds, CancellationToken ct)
    {
        lock (_sync) return Task.FromResult(_all.Where(d => deploymentIds.Contains(d.DeploymentId)).ToList());
    }

    public async Task<bool> TryCreateAsync(Deployment deployment, int maxDeployments, CancellationToken ct) =>
        await TryCreateAsync(deployment, maxDeployments, maxDeployments, ct) == CreateOutcome.Created;

    public Task<CreateOutcome> TryCreateAsync(Deployment deployment, int maxSavedProjects, int maxActiveDeployments, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("create");
            var mine = _all.Where(d => d.UserId == deployment.UserId).ToList();
            if (mine.Count(Lifecycle.IsSaved) >= maxSavedProjects) return Task.FromResult(CreateOutcome.SavedProjectLimitReached);       // as the real one: saved first
            if (mine.Count(Lifecycle.IsActive) >= maxActiveDeployments) return Task.FromResult(CreateOutcome.ActiveDeploymentLimitReached);
            if (mine.Any(d => d.Name == deployment.Name && d.StoppedAt == null)) throw new DeploymentNameInUseException(deployment.Name);   // as the real one
            _all.Add(deployment);
            return Task.FromResult(CreateOutcome.Created);
        }
    }

    public Task<List<Deployment>> GetActiveByNameAsync(string name, CancellationToken ct)
    {
        lock (_sync) return Task.FromResult(_all.Where(d => d.Name == name && d.StoppedAt == null).OrderBy(d => d.CreatedAt).ToList());
    }

    public Task UpdateStatusAsync(string deploymentId, string status, string? lastError, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("status");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.StoppedAt == null && x.UpdateStartedAt == null && x.StopRequestedAt == null);
            if (d is not null) { d.Status = status; d.LastError = lastError; }
            return Task.CompletedTask;
        }
    }

    public Task<UpdateBeginResult> TryBeginUpdateAsync(string deploymentId, Guid userId, DeploymentConfig? next, DateTimeOffset at, CancellationToken ct, bool keepEnvironment = false, EnvironmentChange? environment = null)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("begin-update");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId);
            if (d is null || d.UserId != userId) return Task.FromResult(new UpdateBeginResult(UpdateBeginOutcome.NotFound));
            if (d.StoppedAt is not null) return Task.FromResult(new UpdateBeginResult(UpdateBeginOutcome.NotActive));
            if (d.CreationCompletedAt is null) return Task.FromResult(new UpdateBeginResult(UpdateBeginOutcome.StillCreating));
            if (d.UpdateStartedAt is not null) return Task.FromResult(new UpdateBeginResult(UpdateBeginOutcome.AlreadyUpdating));
            if (d.StopRequestedAt is not null) return Task.FromResult(new UpdateBeginResult(UpdateBeginOutcome.Stopped));

            var previous = DeploymentConfig.From(d);
            if (environment is not null && (environment.ExpectedEnvVarsJson != d.EnvVarsJson || environment.ExpectedEnvMetaJson != d.EnvMetaJson))
                return Task.FromResult(new UpdateBeginResult(UpdateBeginOutcome.EnvironmentChanged));
            // as the real one: decided under the lock
            var effective = environment is not null ? previous with { EnvVarsJson = environment.NewEnvVarsJson, EnvMetaJson = environment.NewEnvMetaJson }
                : next is null ? previous
                : keepEnvironment ? next with { EnvVarsJson = previous.EnvVarsJson, EnvMetaJson = previous.EnvMetaJson }
                : next with { EnvMetaJson = null };
            effective = effective with { BuildVarsJson = environment is null && next is not null ? next.BuildVarsJson ?? previous.BuildVarsJson : previous.BuildVarsJson };
            d.PreviousConfigJson = previous.ToJson();
            (d.ImageRef, d.Port, d.MemoryMb, d.CpuCores, d.DiskMb, d.HealthCheckPath, d.EnvVarsJson, d.EnvMetaJson, d.BuildVarsJson) =
                (effective.ImageRef, effective.Port, effective.MemoryMb, effective.CpuCores, effective.DiskMb, effective.HealthCheckPath, effective.EnvVarsJson, effective.EnvMetaJson, effective.BuildVarsJson);
            d.Status = DeploymentRepository.StatusUpdating;
            d.LastError = null;
            d.Revision++;
            d.UpdateStartedAt = at;
            return Task.FromResult(new UpdateBeginResult(UpdateBeginOutcome.Started, d.Revision, previous, effective));
        }
    }

    public Task<bool> CompleteUpdateAsync(string deploymentId, int revision, DateTimeOffset at, string status, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("complete-update");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.Revision == revision && x.UpdateStartedAt != null && x.StoppedAt == null);
            if (d is null) return Task.FromResult(false);
            d.Status = status; d.LastError = null; d.UpdatedAt = at; d.UpdateStartedAt = null; d.PreviousConfigJson = null;
            return Task.FromResult(true);
        }
    }

    public Task<bool> RollbackUpdateAsync(string deploymentId, int revision, string status, string? lastError, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("rollback-update");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.Revision == revision && x.UpdateStartedAt != null && x.StoppedAt == null);
            if (d is null) return Task.FromResult(false);
            var previous = DeploymentConfig.TryParse(d.PreviousConfigJson) ?? throw new InvalidOperationException("the saved configuration is unreadable");
            (d.ImageRef, d.Port, d.MemoryMb, d.CpuCores, d.DiskMb, d.HealthCheckPath, d.EnvVarsJson, d.EnvMetaJson, d.BuildVarsJson) =
                (previous.ImageRef, previous.Port, previous.MemoryMb, previous.CpuCores, previous.DiskMb, previous.HealthCheckPath, previous.EnvVarsJson, previous.EnvMetaJson, previous.BuildVarsJson);
            d.Status = status; d.LastError = lastError; d.UpdateStartedAt = null; d.PreviousConfigJson = null;
            return Task.FromResult(true);
        }
    }

    public Task<List<Deployment>> GetInterruptedUpdatesAsync(DateTimeOffset startedBefore, int limit, CancellationToken ct)
    {
        lock (_sync)
            return Task.FromResult(_all.Where(d => d.StoppedAt == null && d.UpdateStartedAt != null && d.UpdateStartedAt < startedBefore).OrderBy(d => d.UpdateStartedAt).Take(limit).ToList());
    }

    public Task UpdateAppliedLimitsAsync(string deploymentId, int memoryMb, double cpuCores, int diskMb, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId);
            if (d is not null) { d.MemoryMb = memoryMb; d.CpuCores = cpuCores; d.DiskMb = diskMb; }
            return Task.CompletedTask;
        }
    }

    public Task RequestDeletionAsync(string deploymentId, DateTimeOffset at, string status, string? lastError, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("request-deletion");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.StoppedAt == null);
            if (d is not null) { d.StoppedAt = at; d.Status = status; d.LastError = lastError ?? d.LastError; }
            return Task.CompletedTask;
        }
    }

    public Task MarkDeleteConfirmedAsync(string deploymentId, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("confirm-deletion");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.StoppedAt != null && x.DeleteConfirmedAt == null);
            if (d is not null) { d.DeleteConfirmedAt = at; if (d.Status != DeploymentRepository.StatusFailed) d.Status = DeploymentRepository.StatusStopped; }
            return Task.CompletedTask;
        }
    }

    public Task MarkCreationCompletedAsync(string deploymentId, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("creation-completed");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.CreationCompletedAt == null);
            if (d is not null) d.CreationCompletedAt = at;
            return Task.CompletedTask;
        }
    }

    public Task UpdateLastUsageReportedAtAsync(string deploymentId, DateTimeOffset reportedAt, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId);
            if (d is not null) d.LastUsageReportedAt = reportedAt;
            return Task.CompletedTask;
        }
    }

    private static Deployment Snapshot(Deployment d) => System.Text.Json.JsonSerializer.Deserialize<Deployment>(System.Text.Json.JsonSerializer.Serialize(d))!;

    public Task<LifecycleBeginResult> TryBeginStopAsync(string deploymentId, Guid? ownerId, string by, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("begin-stop");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId);
            var before = d is null ? null : Snapshot(d);
            if (Lifecycle.StopRefusal(d, ownerId) is { } refusal) return Task.FromResult(new LifecycleBeginResult(refusal, before));
            d!.StoppedBy = d.StopRequestedAt is not null && d.StoppedBy == Lifecycle.ByAdmin ? Lifecycle.ByAdmin : by;
            d.StopRequestedAt ??= at;
            d.Status = DeploymentRepository.StatusStopping;
            d.LastError = null;
            return Task.FromResult(new LifecycleBeginResult(LifecycleBeginOutcome.Started, before));
        }
    }

    public Task<bool> CompleteStopAsync(string deploymentId, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("complete-stop");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.StoppedAt == null && x.StopRequestedAt != null && x.StartRequestedAt == null);
            if (d is null) return Task.FromResult(false);
            d.Status = DeploymentRepository.StatusStopped; d.LastError = null;
            return Task.FromResult(true);
        }
    }

    public Task MarkStopIncompleteAsync(string deploymentId, string reason, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.StoppedAt == null && x.StopRequestedAt != null && x.StartRequestedAt == null);
            if (d is not null) { d.Status = DeploymentRepository.StatusStopping; d.LastError = reason; }
            return Task.CompletedTask;
        }
    }

    public Task<LifecycleBeginResult> TryBeginStartAsync(string deploymentId, Guid? ownerId, DateTimeOffset at, CancellationToken ct) =>
        TryBeginStartAsync(deploymentId, ownerId, at, maxActiveDeployments: null, ct);

    public Task<LifecycleBeginResult> TryBeginStartAsync(string deploymentId, Guid? ownerId, DateTimeOffset at, int? maxActiveDeployments, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("begin-start");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId);
            var before = d is null ? null : Snapshot(d);
            if (Lifecycle.StartRefusal(d, ownerId) is { } refusal) return Task.FromResult(new LifecycleBeginResult(refusal, before));
            if (ownerId is { } owner && maxActiveDeployments is { } max
                && _all.Count(x => x.UserId == owner && x.DeploymentId != deploymentId && Lifecycle.IsActive(x)) >= max)
                return Task.FromResult(new LifecycleBeginResult(LifecycleBeginOutcome.ActiveLimitReached, before));
            d!.StartRequestedAt = at; d.Status = DeploymentRepository.StatusStarting; d.LastError = null;
            return Task.FromResult(new LifecycleBeginResult(LifecycleBeginOutcome.Started, before));
        }
    }

    public Task<bool> CompleteStartAsync(string deploymentId, DateTimeOffset at, CancellationToken ct)
    {
        lock (_sync)
        {
            OnWrite?.Invoke("complete-start");
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.StoppedAt == null && x.StartRequestedAt != null);
            if (d is null) return Task.FromResult(false);
            d.StopRequestedAt = null; d.StartRequestedAt = null; d.StoppedBy = null; d.Status = DeploymentRepository.StatusStarting; d.LastError = null; d.LastUsageReportedAt = at;
            return Task.FromResult(true);
        }
    }

    public Task<bool> FailStartAsync(string deploymentId, string reason, CancellationToken ct)
    {
        lock (_sync)
        {
            var d = _all.FirstOrDefault(x => x.DeploymentId == deploymentId && x.StoppedAt == null && x.StartRequestedAt != null);
            if (d is null) return Task.FromResult(false);
            d.StartRequestedAt = null; d.Status = DeploymentRepository.StatusFailed; d.LastError = reason;
            return Task.FromResult(true);
        }
    }

    public Task<(List<Deployment> Items, int Total)> SearchAsync(DeploymentSearch search, CancellationToken ct)
    {
        lock (_sync)
        {
            var q = Lifecycle.Filter(_all.AsQueryable(), search);
            if (!string.IsNullOrWhiteSpace(search.Text))
            {
                var t = search.Text.Trim();
                q = q.Where(d => d.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || d.DeploymentId.Contains(t, StringComparison.OrdinalIgnoreCase));
            }
            var list = q.ToList();
            return Task.FromResult((list.OrderByDescending(d => d.CreatedAt).Skip(Math.Max(0, search.Offset)).Take(Math.Clamp(search.Limit, 1, 200)).ToList(), list.Count));
        }
    }
}


/// <summary>A scriptable Runtime Manager as the Deploy API sees it.</summary>
internal sealed class FakeRuntimeClient : IRuntimeClient
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ContainerStatusResponse?> _statuses = new(StringComparer.Ordinal);

    public bool Available { get; set; } = true;
    public List<string> StopCalls { get; } = [];
    public List<StartRequest> StartCalls { get; } = [];

    /// <summary>Exceptions thrown by the next stop calls, one each, before stops succeed again.</summary>
    public Queue<Exception> StopFailures { get; } = new();

    /// <summary>Replaces the start behaviour (default: succeed, applying exactly what was requested).</summary>
    public Func<StartRequest, CancellationToken, Task<StartResponse>>? StartBehavior { get; set; }

    /// <summary>Replaces the stop behaviour (default: succeed). Runs after <see cref="StopFailures"/>.</summary>
    public Func<string, CancellationToken, Task>? StopBehavior { get; set; }

    public void SetStatus(string deploymentId, ContainerStatusResponse? status) { lock (_sync) _statuses[deploymentId] = status; }

    /// <summary>What the Runtime Manager says it holds (deployment IDs); null makes the list call fail.</summary>
    public List<string>? Held { get; set; } = [];

    public Task<IReadOnlyList<string>> ListDeploymentIdsAsync(CancellationToken ct) =>
        Held is null ? Task.FromException<IReadOnlyList<string>>(new RuntimeException("Runtime Manager list request failed")) : Task.FromResult<IReadOnlyList<string>>([.. Held]);

    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(Available);

    // ---- custom host names ----

    /// <summary>Every PUT of a deployment's custom host names, in order.</summary>
    public List<(string DeploymentId, string[] Hostnames)> HostnameCalls { get; } = [];

    /// <summary>The list each deployment's route carries now (what the Runtime Manager holds).</summary>
    public Dictionary<string, string[]> Hostnames { get; } = new(StringComparer.Ordinal);

    /// <summary>Replaces the hostname behaviour (default: accept, applied when a status says the deployment runs).</summary>
    public Func<string, IReadOnlyList<string>, Task<bool>>? HostnamesBehavior { get; set; }

    /// <summary>What Caddy serves per custom host name (default for a carried name: pending).</summary>
    public Dictionary<string, CertificateStatusResponse> Certificates { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> SetHostnamesAsync(string deploymentId, IReadOnlyList<string> hostnames, CancellationToken ct)
    {
        lock (_sync) HostnameCalls.Add((deploymentId, [.. hostnames]));
        var applied = HostnamesBehavior is null || await HostnamesBehavior(deploymentId, hostnames);
        lock (_sync)
        {
            // As the real Runtime Manager: a name already carried by ANOTHER deployment is refused (409) and nothing changes.
            foreach (var h in hostnames)
                if (Hostnames.Any(kv => kv.Key != deploymentId && kv.Value.Contains(h, StringComparer.OrdinalIgnoreCase)))
                    throw new RuntimeException($"Hostname '{h}' is already served by route 'deploy-other'.", HttpStatusCode.Conflict);
            Hostnames[deploymentId] = [.. hostnames];
        }
        return applied;
    }

    /// <summary>Every PUT of a deployment's subdomains, in order; and what it does (default: applied).</summary>
    public List<(string DeploymentId, string[] Subdomains)> SubdomainCalls { get; } = [];
    public Func<string, IReadOnlyList<string>, Task<bool>>? SubdomainsBehavior { get; set; }

    public Task<bool> SetSubdomainsAsync(string deploymentId, IReadOnlyList<string> subdomains, CancellationToken ct)
    {
        lock (_sync) SubdomainCalls.Add((deploymentId, [.. subdomains]));
        return SubdomainsBehavior is null ? Task.FromResult(true) : SubdomainsBehavior(deploymentId, subdomains);
    }

    public Task<CertificateStatusResponse?> GetCertificateAsync(string hostname, CancellationToken ct)
    {
        lock (_sync)
        {
            if (!Hostnames.Values.Any(list => list.Contains(hostname, StringComparer.OrdinalIgnoreCase))) return Task.FromResult<CertificateStatusResponse?>(null);
            return Task.FromResult<CertificateStatusResponse?>(Certificates.TryGetValue(hostname, out var c) ? c
                : new CertificateStatusResponse { Status = "pending", Detail = "No certificate is served for this name yet; it is being obtained." });
        }
    }

    public List<StartRequest> ReplaceCalls { get; } = [];

    /// <summary>Replaces the replace behaviour (default: succeed, applying exactly what was requested).</summary>
    public Func<StartRequest, CancellationToken, Task<StartResponse>>? ReplaceBehavior { get; set; }

    public Task<StartResponse> ReplaceAsync(StartRequest request, CancellationToken ct)
    {
        lock (_sync) ReplaceCalls.Add(request);
        if (ReplaceBehavior is not null) return ReplaceBehavior(request, ct);
        return Task.FromResult(new StartResponse
        {
            DeploymentId = request.DeploymentId,
            ContainerId = "r-" + request.DeploymentId[..Math.Min(8, request.DeploymentId.Length)],
            PublicUrl = $"https://{request.DeploymentName}.awid.tech",
            AppliedMemoryMb = request.MemoryMb, AppliedCpuCores = request.CpuCores, AppliedDiskMb = request.DiskMb, AppliedPidsLimit = request.PidsLimit,
        });
    }

    public Task<ContainerStatusResponse?> GetStatusAsync(string deploymentId, CancellationToken ct)
    {
        lock (_sync) { _statuses.TryGetValue(deploymentId, out var s); return Task.FromResult(s); }
    }

    public Task<StartResponse> StartAsync(StartRequest request, CancellationToken ct)
    {
        lock (_sync) StartCalls.Add(request);
        if (StartBehavior is not null) return StartBehavior(request, ct);
        return Task.FromResult(new StartResponse
        {
            DeploymentId = request.DeploymentId,
            ContainerId = "c-" + request.DeploymentId[..Math.Min(8, request.DeploymentId.Length)],
            PublicUrl = $"https://{request.DeploymentName}.awid.tech",
            AppliedMemoryMb = request.MemoryMb, AppliedCpuCores = request.CpuCores, AppliedDiskMb = request.DiskMb, AppliedPidsLimit = request.PidsLimit,
        });
    }

    public Task StopAsync(string deploymentId, CancellationToken ct)
    {
        lock (_sync)
        {
            StopCalls.Add(deploymentId);
            if (StopFailures.Count > 0) return Task.FromException(StopFailures.Dequeue());
        }
        return StopBehavior is null ? Task.CompletedTask : StopBehavior(deploymentId, ct);
    }

    public RuntimeDiagnosticsResponse? Diagnostics { get; set; }

    public Task<RuntimeDiagnosticsResponse> GetDiagnosticsAsync(CancellationToken ct) =>
        Diagnostics is null ? Task.FromException<RuntimeDiagnosticsResponse>(new RuntimeException("diagnostics unavailable")) : Task.FromResult(Diagnostics);

    /// <summary>Every non-destructive stop (POST .../stop), and what it does (default: succeed). Never the delete: see <see cref="StopCalls"/>.</summary>
    public List<string> SuspendCalls { get; } = [];
    public Func<string, CancellationToken, Task>? SuspendBehavior { get; set; }

    public Task SuspendAsync(string deploymentId, CancellationToken ct)
    {
        lock (_sync) SuspendCalls.Add(deploymentId);
        return SuspendBehavior is null ? Task.CompletedTask : SuspendBehavior(deploymentId, ct);
    }

    /// <summary>The (deployment, tail) of every log request, and what the Runtime Manager answers (null = no such container).</summary>
    public List<(string DeploymentId, int Tail)> LogCalls { get; } = [];
    public string? Logs { get; set; }

    public Task<string?> GetLogsAsync(string deploymentId, int tail, CancellationToken ct)
    {
        lock (_sync) LogCalls.Add((deploymentId, tail));
        return Task.FromResult(Logs);
    }
}

/// <summary>The Deploy API's endpoints on a real loopback Kestrel listener, wired to the in-memory fakes. No database, no Runtime Manager.</summary>
internal sealed class DeployApp : IAsyncDisposable
{
    public const string Token = "deploy-test-token";
    public const string AcrHost = "registry.example.com";
    public static readonly Guid UserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public WebApplication App { get; }
    public HttpClient Client { get; }
    public FakeDeploymentRepository Repo { get; } = new();
    public FakeRuntimeClient Runtime { get; } = new();
    public InMemoryDeploymentEventStore Events { get; } = new();
    public FakeDomainRepository Domains { get; } = new();
    public FakeDns Dns { get; } = new();
    public FakeClock Clock { get; } = new();
    public FakeImageBuilder Builder { get; } = new();
    public FakePushCredentials PushCredentials { get; } = new();
    private readonly string _sources = Directory.CreateTempSubdirectory("awid-sources-").FullName;
    public DeployOptions Options { get; }

    /// <summary>The protector this host uses: by default the real one on a key ring that lives in memory (shared by the tests of one run), so values are really encrypted.</summary>
    public IEnvironmentProtector Protector { get; }

    private DeployApp(Action<DeployOptions>? configure, int maxDeployments, bool realCoreApi, IEnvironmentProtector? protector, int maxCustomDomains, string? database, Action<IServiceCollection>? services)
    {
        Protector = protector ?? TestEnvironment.Shared;
        Options = new DeployOptions
        {
            GatewayDeployServiceTokenSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Token))).ToLowerInvariant(),
            CoreUrl = "http://core.invalid", DeployCoreServiceSecret = "s", AcrHostname = AcrHost,
        };
        // Custom domains on, with documentation addresses as the VM's public ones.
        Options.CustomDomains.Enabled = true;
        Options.CustomDomains.ExpectedIPv4 = [FakeDns.AwidIPv4];
        configure?.Invoke(Options);

        var builder = WebApplication.CreateBuilder(["--environment", "Testing"]);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(Options));
        // With a database: the real stores, as in production. Without one: the in-memory repository, and stores that would fail if a test reached them.
        builder.Services.AddDbContext<DeployDbContext>(o => o.UseNpgsql(database ?? "Host=127.0.0.1;Port=1;Database=none;Username=none").UseSnakeCaseNamingConvention());
        if (database is null) builder.Services.AddSingleton<IDeploymentRepository>(Repo);
        else builder.Services.AddScoped<IDeploymentRepository, DeploymentRepository>();
        builder.Services.AddScoped<IAddressStore, AddressStore>();
        builder.Services.AddScoped<AddressService>();
        if (database is null) builder.Services.AddSingleton<IBuildStore, NoBuildStore>();
        else builder.Services.AddScoped<IBuildStore, BuildStore>();
        builder.Services.AddScoped<BuildService>();
        builder.Services.AddSingleton<BuildSignal>();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton<SourceArchive>();
        builder.Services.AddSingleton<RegistryAlias>();
        builder.Services.AddSingleton<IImageBuildClient>(Builder);
        builder.Services.AddSingleton<IPushCredentials>(PushCredentials);
        builder.Services.AddSingleton<IEnvironmentProtector>(Protector);
        builder.Services.AddSingleton<IRuntimeClient>(Runtime);
        builder.Services.AddSingleton<IDeploymentEventStore>(Events);
        builder.Services.AddSingleton<IDomainRepository>(Domains);
        builder.Services.AddSingleton<IDnsLookup>(Dns);
        builder.Services.AddScoped<DomainChecks>();
        builder.Services.AddScoped<DomainService>();
        builder.Services.AddSingleton<DomainLocks>();
        builder.Services.AddSingleton<TimeProvider>(Clock);
        builder.Services.AddScoped<DeletionConfirmer>();
        builder.Services.AddDeploymentUpdates();
        builder.Services.AddScoped<GatewayTokenAuthFilter>();
        builder.Services.AddScoped<CoreApiClient>();
        if (realCoreApi)
            builder.Services.AddCoreApiHttpClient();   // the production registration; talks to Options.CoreUrl
        else
        {
            Plan.MaxCustomDomains = maxCustomDomains;
            builder.Services.AddHttpClient("core-api").ConfigurePrimaryHttpMessageHandler(() => new EntitlementsHandler(maxDeployments, Plan));
        }

        Options.SourceDirectory = _sources;
        services?.Invoke(builder.Services);
        App = builder.Build();
        App.Use(next => http => App.Services.GetRequiredService<RegistryAlias>().InvokeAsync(http, next));   // as Program does: outermost
        App.MapDeployApi();
        App.StartAsync().GetAwaiter().GetResult();

        var address = App.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        Client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(30) };
        Client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
    }

    /// <param name="realCoreApi">True: the Core API client really calls <see cref="DeployOptions.CoreUrl"/> (a real Gateway) instead of answering from a canned entitlements response.</param>
    /// <param name="protector">Replaces the environment protector (a test of what happens when the key ring does not work).</param>
    public static DeployApp Start(Action<DeployOptions>? configure = null, int maxDeployments = 2, bool realCoreApi = false, IEnvironmentProtector? protector = null, int maxCustomDomains = 3, string? database = null, Action<IServiceCollection>? services = null) => new(configure, maxDeployments, realCoreApi, protector, maxCustomDomains, database, services);

    /// <summary>The scheme and authority this Deploy API listens on (loopback, OS-assigned port).</summary>
    public string Address => Client.BaseAddress!.GetLeftPart(UriPartial.Authority);

    public HttpRequestMessage Request(HttpMethod method, string path, object? body = null, Guid? user = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Awid-User-Id", (user ?? UserId).ToString());
        request.Headers.Add("X-Awid-Email", "user@example.invalid");
        request.Headers.Add("X-Awid-Email-Verified", "true");
        if (body is not null) request.Content = System.Net.Http.Json.JsonContent.Create(body);
        return request;
    }

    public static object ValidBody(string name = "my-app", Guid? user = null, string? image = null) => new
    {
        name,
        imageRef = image ?? $"{AcrHost}/{(user ?? UserId).ToString("D")}/app@sha256:{new string('a', 64)}",
        port = 8080, memoryMb = 256, cpuCores = 0.25, diskMb = 512, healthCheckPath = "/health",
    };

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
        try { Directory.Delete(_sources, recursive: true); } catch (IOException) { }
    }

    /// <summary>The plan the fake Core reports, changeable during a test: a downgrade, an upgrade, a lapse (no plan) or a Core that does not answer.</summary>
    public TestPlan Plan { get; } = new();

    internal sealed class TestPlan
    {
        public int MaxCustomDomains { get; set; }
        /// <summary>The account has no Deploy plan (a lapsed subscription): the Core answers with no entitlements.</summary>
        public bool None { get; set; }
        /// <summary>The Core answers 503.</summary>
        public bool Down { get; set; }
        /// <summary>The account's renewal payment failed: the Core answers <c>payment_due</c> with no entitlements.</summary>
        public bool PaymentDue { get; set; }
        /// <summary>The account is suspended: the Core answers <c>suspended</c> with no entitlements.</summary>
        public bool Suspended { get; set; }
    }

    private sealed class EntitlementsHandler(int maxDeployments, TestPlan plan) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(plan.Down ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : plan.None || plan.PaymentDue || plan.Suspended
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"deploy\":null,\"access\":\"{(plan.Suspended ? "suspended" : plan.PaymentDue ? "payment_due" : "none")}\"}}", Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"deploy\":{{\"maxDeployments\":{maxDeployments},\"maxMemoryMb\":1024,\"maxCpuCores\":2,\"maxDiskMb\":4096,\"maxCustomDomains\":{plan.MaxCustomDomains}}}}}", Encoding.UTF8, "application/json"),
            });
    }
}

internal static class TestEnvironment
{
    /// <summary>The real <see cref="DataProtectionEnvironmentProtector"/> over an ephemeral (in-memory) key ring.</summary>
    public static IEnvironmentProtector NewProtector() => new DataProtectionEnvironmentProtector(new EphemeralDataProtectionProvider());

    /// <summary>One protector for the run, so that a helper without a host (an assertion on a row) can open what any test host stored.</summary>
    public static IEnvironmentProtector Shared { get; } = NewProtector();

    /// <summary>The stored form of an environment, as the Deploy API would write it.</summary>
    public static string Stored(IEnvironmentProtector protector, params (string Key, string Value)[] variables) =>
        protector.Protect(variables.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal));
}

/// <summary>Works like the real protector until a test makes it fail: the key ring that cannot protect, or cannot open what it protected.</summary>
internal sealed class FlakyProtector(IEnvironmentProtector inner) : IEnvironmentProtector
{
    public bool FailProtect { get; set; }
    public bool FailUnprotect { get; set; }

    /// <summary>Runs inside every <see cref="Protect"/>, before it answers: a test changes the world at the worst moment.</summary>
    public Action? OnProtect { get; set; }

    private static EnvironmentProtectionException Broken(string what) => new($"simulated: the key ring cannot {what}");

    public string Protect(IReadOnlyDictionary<string, string> environment) { OnProtect?.Invoke(); return FailProtect ? throw Broken("protect") : inner.Protect(environment); }
    public Dictionary<string, string> Unprotect(string stored) => FailUnprotect ? throw Broken("open") : inner.Unprotect(stored);
    public string[] Names(string stored) => FailUnprotect ? throw Broken("open") : inner.Names(stored);
    public bool IsProtected(string stored) => inner.IsProtected(stored);
    public void SelfTest() { if (FailProtect || FailUnprotect) throw Broken("do a round trip"); inner.SelfTest(); }
}

internal static class DeployTestData
{
    public static Deployment Row(string id, string status = DeploymentRepository.StatusRunning, Guid? user = null, DateTimeOffset? createdAt = null) => new()
    {
        DeploymentId = id,
        UserId = user ?? DeployApp.UserId,
        Name = "test-app",
        ImageRef = $"{DeployApp.AcrHost}/{(user ?? DeployApp.UserId):D}/app@sha256:{new string('a', 64)}",
        PublicUrl = "https://test-app.awid.tech",
        Status = status,
        CreatedAt = createdAt ?? new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero),
        CreationCompletedAt = createdAt ?? new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero),   // an existing deployment whose first start is over
    };

    public static ContainerStatusResponse RuntimeStatus(string id, DeploymentStatus status) => new()
    {
        DeploymentId = id, DeploymentName = "test-app", Status = status, ContainerId = "abc123", PublicUrl = null,
        StartedAt = DateTimeOffset.UtcNow, RestartCount = 0, LastError = null,
    };

    public static (IServiceScopeFactory Scopes, IServiceProvider Provider) Scopes(FakeDeploymentRepository repo, FakeRuntimeClient runtime, TimeProvider clock, DeployOptions? options = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDeploymentRepository>(repo);
        services.AddSingleton(TestEnvironment.Shared);
        services.AddSingleton<IRuntimeClient>(runtime);
        services.AddSingleton(clock);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options ?? new DeployOptions()));
        services.AddScoped<DeletionConfirmer>();
        services.AddDeploymentUpdates();
        services.AddSingleton<IDeploymentEventStore>(new InMemoryDeploymentEventStore());
        services.AddLogging();
        services.AddSingleton<ILogger<DeletionConfirmer>>(NullLogger<DeletionConfirmer>.Instance);
        services.AddSingleton<ILogger<DeploymentUpdater>>(NullLogger<DeploymentUpdater>.Instance);
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IServiceScopeFactory>(), provider);
    }
}
