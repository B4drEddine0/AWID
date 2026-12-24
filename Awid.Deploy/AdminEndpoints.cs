using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.AspNetCore.Mvc;

namespace Awid.Deploy;

/// <summary>
/// What the administration dashboard reads and does across ALL users' deployments: <c>/api/operator/admin/*</c>. Deliberately NOT under <c>/api/deploy</c>: the Gateway's user proxy
/// only forwards that prefix, so no user request can reach these. Every request needs the service token (like everything here) AND the marker header
/// <c>X-Awid-Operator: admin</c> that only the Gateway's /api/admin endpoints set, after they authenticated the administrator and checked the role. The administrator's id comes in
/// <c>X-Awid-Admin-Id</c> (for the logs; the Gateway's own audit record is the authoritative one).
///
/// Nothing here returns an environment VALUE, a decrypted credential or a stored configuration blob: only names, counts and states.
/// </summary>
public static class AdminEndpoints
{
    public const string Marker = "admin";

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operator/admin")
            .AddEndpointFilter<GatewayTokenAuthFilter>()
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                if (!string.Equals(http.Request.Headers[DeployEndpoints.OperatorHeader].ToString(), Marker, StringComparison.Ordinal))
                    return Results.Json(new ProblemDetails { Title = "Forbidden", Detail = "This is the administrators' endpoint.", Status = 403 }, statusCode: 403);
                return await next(context);
            });

        group.MapGet("/deployments", ListAsync);
        group.MapGet("/deployments/{id}", GetAsync);
        group.MapPost("/deployments/{id}/stop", StopAsync);
        group.MapPost("/deployments/{id}/start", StartAsync);
        group.MapPost("/deployments/{id}/restart", RestartAsync);
        group.MapGet("/stats", StatsAsync);
        group.MapGet("/events", EventsAsync);
        group.MapGet("/runtime", RuntimeAsync);
        group.MapGet("/domains", DomainsAsync);
        group.MapGet("/domains/{domainId:guid}", DomainAsync);
        group.MapPost("/domains/{domainId:guid}/release", ReleaseDomainAsync);
    }

    /// <summary>
    /// A custom domain claim as an operator sees it: who holds it, for which deployment, and its DNS, ownership, serving and certificate state. NEVER its verification
    /// value (it proves ownership of the name, and nothing an operator does needs it). <c>Suspension</c> is the effective reason (including a missing ownership
    /// record); <c>HttpsReady</c> is false for a certificate whose end date has passed, whatever was stored.
    /// </summary>
    public sealed record AdminDomainView(
        Guid Id, string Hostname, string DeploymentId, string? DeploymentName, string? DeploymentState, Guid UserId, string Status, string? Suspension,
        DateTimeOffset? SuspendedAt, DateTimeOffset CreatedAt, DateTimeOffset? VerifiedAt, DateTimeOffset? ActivatedAt, DateTimeOffset? OwnershipConfirmedAt,
        DateTimeOffset? OwnershipLostSince, DateTimeOffset? RoutingConfirmedAt, DateTimeOffset? LastCheckedAt, string? Problem, string CertificateStatus,
        DateTimeOffset? CertificateNotAfter, DateTimeOffset? CertificateCheckedAt, string? CertificateDetail, bool HttpsReady, DateTimeOffset? RemovedAt, string? RemovedReason);

    private static async Task<AdminDomainView> DomainViewAsync(CustomDomain d, IDeploymentRepository repo, DateTimeOffset now, CancellationToken ct)
    {
        var deployment = await repo.GetAsync(d.DeploymentId, ct);
        var expired = d.Status == CustomDomainStatuses.Active && d.CertificateNotAfter is { } end && end <= now;
        return new AdminDomainView(
            d.Id, d.Hostname, d.DeploymentId, deployment?.Name, deployment is null ? null : Lifecycle.DisplayState(deployment), d.UserId, d.Status,
            d.Suspension ?? (d.Status == CustomDomainStatuses.Suspended ? CustomDomainSuspensions.OwnershipLost : null), d.SuspendedAt, d.CreatedAt, d.VerifiedAt,
            d.ActivatedAt, d.OwnershipConfirmedAt, d.OwnershipLostSince, d.RoutingConfirmedAt, d.LastCheckedAt, d.LastError,
            expired ? CustomDomainCertificates.Invalid : d.CertificateStatus, d.CertificateNotAfter, d.CertificateCheckedAt,
            expired ? "The certificate has expired and was not renewed." : d.CertificateDetail,
            d.RemovedAt is null && d.Status == CustomDomainStatuses.Active && CustomDomainCertificates.Ready(d.CertificateStatus, d.CertificateNotAfter, now),
            d.RemovedAt, d.RemovedReason);
    }

    private static readonly string[] DomainStatuses =
        [CustomDomainStatuses.Pending, CustomDomainStatuses.Verified, CustomDomainStatuses.Active, CustomDomainStatuses.Suspended];

    /// <summary>
    /// The open (not removed) custom domain claims. <c>?hostname=app.example.com</c>: every claim of exactly that name (normalised like a user's input; 400 when it
    /// is not a host name). Otherwise a page of all claims, newest first: <c>q</c> (part of the name), <c>status</c>, <c>offset</c>, <c>limit</c> (1-100, default 50).
    /// Always <c>{ claims, total, offset, limit }</c>, plus <c>hostname</c> for an exact lookup.
    /// </summary>
    private static async Task<IResult> DomainsAsync(string? hostname, string? q, string? status, int? offset, int? limit, IDomainRepository domains, IDeploymentRepository repo,
        DomainService service, TimeProvider time, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (!string.IsNullOrWhiteSpace(hostname))
        {
            var (name, problem) = service.Normalize(hostname);
            if (name is null) return Results.Problem(problem ?? "Give a host name.", statusCode: 400, title: "Invalid domain name");
            var exact = new List<AdminDomainView>();
            foreach (var d in await domains.ListOpenByHostnameAsync(name, ct)) exact.Add(await DomainViewAsync(d, repo, now, ct));
            return Results.Ok(new { hostname = name, claims = exact, total = exact.Count, offset = 0, limit = exact.Count });
        }

        if (!string.IsNullOrWhiteSpace(status) && !DomainStatuses.Contains(status.Trim()))
            return Results.Problem($"status must be one of: {string.Join(", ", DomainStatuses)}.", statusCode: 400, title: "Invalid filter");
        var part = q?.Trim().TrimEnd('.').ToLowerInvariant();
        var skip = Math.Max(0, offset ?? 0);
        var take = Math.Clamp(limit ?? 50, 1, 100);
        // Every open claim fits in memory: the plans allow at most a few per account.
        var matching = (await domains.ListOpenAsync(ct))
            .Where(d => string.IsNullOrEmpty(part) || d.Hostname.Contains(part, StringComparison.Ordinal))
            .Where(d => string.IsNullOrWhiteSpace(status) || d.Status == status.Trim())
            .OrderByDescending(d => d.CreatedAt).ThenBy(d => d.Id)
            .ToList();
        var views = new List<AdminDomainView>();
        foreach (var d in matching.Skip(skip).Take(take)) views.Add(await DomainViewAsync(d, repo, now, ct));
        return Results.Ok(new { claims = views, total = matching.Count, offset = skip, limit = take });
    }

    /// <summary><c>GET /domains/{domainId}</c>: one claim, also after it was removed or released (with when and why), so a release can be confirmed. 404 when unknown.</summary>
    private static async Task<IResult> DomainAsync(Guid domainId, IDomainRepository domains, IDeploymentRepository repo, TimeProvider time, CancellationToken ct)
    {
        var d = await domains.GetAsync(domainId, ct);
        return d is null ? Results.NotFound() : Results.Ok(await DomainViewAsync(d, repo, time.GetUtcNow(), ct));
    }

    /// <summary>
    /// <c>POST /domains/{domainId}/release</c>: releases a claim whatever its state (for example so the name's new owner can claim it): it is removed, the
    /// deployment's list of names is sent to the Runtime Manager at once and again by the monitor until confirmed, and the owner's history records it.
    /// 200 with <c>routeUpdated</c> true when the Runtime Manager confirmed; 202 when it is still to confirm (the name is released either way); 404 when no open claim.
    /// </summary>
    private static async Task<IResult> ReleaseDomainAsync(Guid domainId, HttpContext http, DomainService service, IDomainRepository domains, IDeploymentRepository repo,
        TimeProvider time, ILogger<DomainService> logger, CancellationToken ct)
    {
        var (released, routeUpdated) = await service.ReleaseAsync(domainId, ct);
        if (released is null) return Results.NotFound();
        logger.LogWarning("Administrator {Admin} released custom domain {Hostname} of deployment {DeploymentId}.", AdminOf(http), released.Hostname, released.DeploymentId);
        // The claim as it is now (removed, with when and why), so the administrator sees what the server recorded.
        var view = await DomainViewAsync(await domains.GetAsync(domainId, ct) ?? released, repo, time.GetUtcNow(), ct);
        return Results.Json(new { released = view, routeUpdated }, statusCode: routeUpdated ? 200 : 202);
    }

    private static string AdminOf(HttpContext http) => Guid.TryParse(http.Request.Headers["X-Awid-Admin-Id"].ToString(), out var id) ? id.ToString("D") : "unknown";

    /// <summary>A deployment as an administrator sees it: state, owner, resources and health. The environment is only COUNTED.</summary>
    public sealed record AdminDeploymentView(
        string DeploymentId, string Name, Guid UserId, string State, string PublicUrl, string ImageRef, int Port, int MemoryMb, double CpuCores, int DiskMb, string HealthCheckPath,
        int? EnvVarCount, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt, DateTimeOffset? StoppedSince, string? StoppedBy, DateTimeOffset? DeletedAt, string? LastError, int RestartCount);

    private static AdminDeploymentView View(Deployment d, IEnvironmentProtector protector, string? live = null)
    {
        int? count;
        try { count = protector.Names(d.EnvVarsJson).Length; }
        catch (EnvironmentProtectionException) { count = null; }
        return new AdminDeploymentView(d.DeploymentId, d.Name, d.UserId, Lifecycle.DisplayState(d, live), d.PublicUrl, d.ImageRef, d.Port, d.MemoryMb, d.CpuCores, d.DiskMb,
            d.HealthCheckPath, count, d.CreatedAt, d.UpdatedAt, d.StoppedAt is null ? d.StopRequestedAt : null, d.StoppedAt is null ? d.StoppedBy : null, d.StoppedAt, d.LastError, d.RestartCount);
    }

    private static async Task<IResult> ListAsync(
        IDeploymentRepository repo, IEnvironmentProtector protector,
        [FromQuery] Guid? userId, [FromQuery] string? state, [FromQuery] string? q, [FromQuery] bool? includeDeleted, [FromQuery] int? offset, [FromQuery] int? limit, CancellationToken ct)
    {
        var (items, total) = await repo.SearchAsync(new DeploymentSearch
        {
            UserId = userId, State = state, Text = q is { Length: > 100 } ? q[..100] : q, IncludeDeleted = includeDeleted ?? false, Offset = offset ?? 0, Limit = limit ?? 50,
        }, ct);
        return Results.Ok(new { total, items = items.Select(d => View(d, protector)) });
    }

    private static async Task<IResult> GetAsync(string id, IDeploymentRepository repo, IRuntimeClient runtime, IEnvironmentProtector protector, IDeploymentEventStore events, CancellationToken ct)
    {
        var d = await repo.GetAsync(id, ct);
        if (d is null) return Results.NotFound();

        // The Runtime Manager's own view (health, restarts, last error), when it is meant to run and can be asked.
        object? runtimeView = null;
        string? live = null;
        if (d.StoppedAt is null && d.StopRequestedAt is null)
        {
            try
            {
                var status = await runtime.GetStatusAsync(id, ct);
                if (status is not null)
                {
                    live = status.Status.ToString().ToLowerInvariant();
                    runtimeView = new { status = live, status.RestartCount, status.LastError, status.StartedAt };
                }
                else runtimeView = new { status = "not_held" };
            }
            catch (RuntimeException) { runtimeView = new { status = "unreachable" }; }
        }

        var history = await events.ListAsync(new DeploymentEventQuery { DeploymentId = id, Limit = 100 }, ct);
        return Results.Ok(new { deployment = View(d, protector, live), runtime = runtimeView, events = history.Select(EventView.From) });
    }

    private static async Task<IResult> StopAsync(string id, HttpContext http, IDeploymentRepository repo, IRuntimeClient runtime, DeploymentLifecycle lifecycle, IEnvironmentProtector protector,
        IHostApplicationLifetime lifetime, ILogger<DeploymentLifecycle> logger, CancellationToken ct)
    {
        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is unavailable; nothing was changed.", statusCode: 503, title: "Runtime Manager unavailable");
        logger.LogWarning("Administrator {Admin} is stopping deployment {DeploymentId}.", AdminOf(http), id);
        var result = await lifecycle.StopAsync(id, ownerId: null, DeploymentActors.Admin, lifetime.ApplicationStopping);
        return await LifecycleEndpoints.ResultAsync(result, id, repo, protector, logger);
    }

    private static async Task<IResult> StartAsync(string id, HttpContext http, IDeploymentRepository repo, IRuntimeClient runtime, CoreApiClient coreApi, DeploymentLifecycle lifecycle,
        IEnvironmentProtector protector, DomainService domains, IHostApplicationLifetime lifetime, ILogger<DeploymentLifecycle> logger, CancellationToken ct)
    {
        var d = await repo.GetAsync(id, ct);
        if (d is null) return Results.NotFound();
        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is unavailable; nothing was changed.", statusCode: 503, title: "Runtime Manager unavailable");
        if (await OwnerPlanRefusalAsync(d, "started", coreApi, logger, ct) is { } refused) return refused;
        logger.LogWarning("Administrator {Admin} is starting deployment {DeploymentId}.", AdminOf(http), id);
        // limits: null keeps the one deliberate privilege of an administrator's start: it is not counted against the owner's running-deployments limit. The RESOURCES are not a
        // privilege: they were checked against the owner's current plan just above, and the lifecycle runs exactly what the record says.
        var result = await lifecycle.StartAsync(id, ownerId: null, DeploymentActors.Admin, limits: null, lifetime.ApplicationStopping);
        if (result.Kind == LifecycleKind.Started) await domains.RestoreAfterStartAsync(id, CancellationToken.None);
        return await LifecycleEndpoints.ResultAsync(result, id, repo, protector, logger);
    }

    private static async Task<IResult> RestartAsync(string id, HttpContext http, IDeploymentRepository repo, IRuntimeClient runtime, CoreApiClient coreApi, DeploymentUpdater updater,
        DeploymentHistory history, IEnvironmentProtector protector, IHostApplicationLifetime lifetime, ILogger<DeploymentLifecycle> logger, CancellationToken ct)
    {
        var d = await repo.GetAsync(id, ct);
        if (d is null) return Results.NotFound();
        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is unavailable; nothing was changed.", statusCode: 503, title: "Runtime Manager unavailable");
        if (await OwnerPlanRefusalAsync(d, "restarted", coreApi, logger, ct) is { } refused) return refused;
        try { protector.Names(d.EnvVarsJson); }
        catch (EnvironmentProtectionException) { return Results.Problem("The deployment's environment cannot be opened; the restart was not begun.", statusCode: 500, title: "Environment unavailable"); }

        logger.LogWarning("Administrator {Admin} is restarting deployment {DeploymentId}.", AdminOf(http), id);
        var outcome = await updater.UpdateAsync(d.UserId, id, d.Name, next: null, lifetime.ApplicationStopping);
        await DeployEndpoints.RecordOutcomeAsync(history, d, outcome, "restart", DeploymentActors.Admin);
        return await DeployEndpoints.OutcomeResultAsync(outcome, id, d, d.UserId, repo, protector, logger, "restart");
    }

    /// <summary>
    /// An administrator's start or restart runs the deployment on the OWNER's plan, so the owner's CURRENT entitlement is fetched and the saved resources checked against it
    /// (<see cref="PlanLimits.SavedRefusal"/>), exactly as for the owner: an administrator's action cannot run a deployment above what its owner pays for. Grandfathered and
    /// administrator-granted plans are part of that entitlement, so they apply here unchanged; to run a larger deployment, the owner's plan or grant is what changes. An owner without
    /// a Deploy plan (no paid plan, payment due, suspended) has no resources to run it on: refused too. The Core unreachable: refused (503), nothing changed. Null: it may go ahead.
    /// </summary>
    private static async Task<IResult?> OwnerPlanRefusalAsync(Deployment d, string operation, CoreApiClient coreApi, ILogger logger, CancellationToken ct)
    {
        DeployEntitlements? entitlements;
        string? access;
        try { (entitlements, access) = await coreApi.GetEntitlementsWithAccessAsync(d.UserId, ct); }
        catch (Exception ex) when (ex is CoreApiException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogError(ex, "The plan of the owner of deployment {DeploymentId} could not be checked; the administrator's action was not begun.", d.DeploymentId);
            return Results.Problem($"The owner's plan could not be checked right now, so the deployment was not {operation}. Nothing was changed. Try again later.", statusCode: 503, title: "Plan could not be checked");
        }

        if (entitlements is null)
        {
            var why = access switch { "suspended" => "the account is suspended", "payment_due" => "a payment is due", _ => "the owner has no paid plan" };
            return Results.Problem($"The owner has no active AWID Deploy plan ({why}), so the deployment was not {operation}. Nothing was changed. If it should run, set the owner's plan or grant in Administration first.",
                statusCode: 409, title: "Owner has no Deploy plan");
        }

        return PlanLimits.SavedRefusal(d, entitlements, operation, PlanCheckCaller.Admin);
    }

    /// <summary>
    /// Counts by state, the resources ALLOCATED to deployments that are meant to run (their limits, not measured use: that is what the platform reserves), and the same per owner
    /// (for the user list). Read from the database, which the reconciliation keeps in line with the Runtime Manager.
    /// </summary>
    private static async Task<IResult> StatsAsync(IDeploymentRepository repo, CancellationToken ct)
    {
        var all = await repo.GetAllActiveAsync(ct);
        var states = all.GroupBy(d => Lifecycle.DisplayState(d)).ToDictionary(g => g.Key, g => g.Count());
        bool Runs(Deployment d) => d.StopRequestedAt is null;
        var running = all.Where(Runs).ToList();
        var byUser = all.GroupBy(d => d.UserId).Select(g => new
        {
            userId = g.Key,
            deployments = g.Count(),
            running = g.Count(Runs),
            stopped = g.Count(d => !Runs(d)),
            failed = g.Count(d => d.Status is DeploymentRepository.StatusFailed or DeploymentRepository.StatusCrashLooping),
            memoryMb = g.Where(Runs).Sum(d => d.MemoryMb),
            cpuCores = Math.Round(g.Where(Runs).Sum(d => d.CpuCores), 3),
            diskMb = g.Where(Runs).Sum(d => d.DiskMb),
        });
        return Results.Ok(new
        {
            total = all.Count,
            byState = states,
            allocated = new { memoryMb = running.Sum(d => d.MemoryMb), cpuCores = Math.Round(running.Sum(d => d.CpuCores), 3), diskMb = running.Sum(d => d.DiskMb) },
            byUser,
        });
    }

    private static async Task<IResult> EventsAsync(IDeploymentEventStore events,
        [FromQuery] string? deploymentId, [FromQuery] Guid? userId, [FromQuery] string? type, [FromQuery] string? q, [FromQuery] long? before, [FromQuery] int? limit, CancellationToken ct)
    {
        var types = string.IsNullOrWhiteSpace(type) ? null
            : type == "failures" ? DeploymentEventTypes.Failures.ToList()
            : type.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(20).ToList();
        var list = await events.ListAsync(new DeploymentEventQuery
        {
            DeploymentId = deploymentId, UserId = userId, Types = types, Text = q is { Length: > 100 } ? q[..100] : q, BeforeId = before, Limit = Math.Clamp(limit ?? 100, 1, 500),
        }, ct);
        return Results.Ok(list.Select(e => new { e.Id, e.DeploymentId, e.DeploymentName, e.UserId, e.Type, e.Actor, e.Message, e.CreatedAt, EventView.From(e).Severity }));
    }

    /// <summary>The Runtime Manager's health and diagnostics, or why they are not available.</summary>
    private static async Task<IResult> RuntimeAsync(IRuntimeClient runtime, CancellationToken ct)
    {
        if (!await runtime.IsAvailableAsync(ct)) return Results.Ok(new { reachable = false });
        try { return Results.Ok(new { reachable = true, diagnostics = await runtime.GetDiagnosticsAsync(ct) }); }
        catch (RuntimeException ex) { return Results.Ok(new { reachable = true, diagnostics = (RuntimeDiagnosticsResponse?)null, problem = ex.Message }); }
    }
}
