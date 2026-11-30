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

    private static async Task<IResult> StartAsync(string id, HttpContext http, IDeploymentRepository repo, IRuntimeClient runtime, DeploymentLifecycle lifecycle, IEnvironmentProtector protector,
        IHostApplicationLifetime lifetime, ILogger<DeploymentLifecycle> logger, CancellationToken ct)
    {
        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is unavailable; nothing was changed.", statusCode: 503, title: "Runtime Manager unavailable");
        logger.LogWarning("Administrator {Admin} is starting deployment {DeploymentId}.", AdminOf(http), id);
        // An administrator's start keeps the limits the row holds (they were clamped to the owner's plan when they were set).
        var result = await lifecycle.StartAsync(id, ownerId: null, DeploymentActors.Admin, limits: null, lifetime.ApplicationStopping);
        return await LifecycleEndpoints.ResultAsync(result, id, repo, protector, logger);
    }

    private static async Task<IResult> RestartAsync(string id, HttpContext http, IDeploymentRepository repo, IRuntimeClient runtime, DeploymentUpdater updater, DeploymentHistory history,
        IEnvironmentProtector protector, IHostApplicationLifetime lifetime, ILogger<DeploymentLifecycle> logger, CancellationToken ct)
    {
        var d = await repo.GetAsync(id, ct);
        if (d is null) return Results.NotFound();
        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is unavailable; nothing was changed.", statusCode: 503, title: "Runtime Manager unavailable");
        try { protector.Names(d.EnvVarsJson); }
        catch (EnvironmentProtectionException) { return Results.Problem("The deployment's environment cannot be opened; the restart was not begun.", statusCode: 500, title: "Environment unavailable"); }

        logger.LogWarning("Administrator {Admin} is restarting deployment {DeploymentId}.", AdminOf(http), id);
        var outcome = await updater.UpdateAsync(d.UserId, id, d.Name, next: null, lifetime.ApplicationStopping);
        await DeployEndpoints.RecordOutcomeAsync(history, d, outcome, "restart", DeploymentActors.Admin);
        return await DeployEndpoints.OutcomeResultAsync(outcome, id, d, d.UserId, repo, protector, logger, "restart");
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
