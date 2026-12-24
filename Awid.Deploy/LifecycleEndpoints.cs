using Awid.Deploy.Data;
using Microsoft.AspNetCore.Mvc;

namespace Awid.Deploy;

/// <summary>
/// The owner's stop and start (<c>POST /api/deploy/deployments/{id}/stop|start</c>), the activity history of a deployment (<c>GET .../events</c>) and the owner's recent notable events
/// across deployments (<c>GET /api/deploy/events</c>, what the dashboard's notifications are made of). Stop keeps everything but the container; Delete stays the only way to remove a
/// deployment. See <see cref="DeploymentLifecycle"/>.
/// </summary>
public static class LifecycleEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/deployments/{id}/stop", StopAsync);
        group.MapPost("/deployments/{id}/start", StartAsync);
        group.MapGet("/deployments/{id}/events", DeploymentEventsAsync);
        group.MapGet("/events", RecentEventsAsync);
    }

    private static async Task<IResult> StopAsync(
        string id, HttpContext http, IDeploymentRepository repo, IRuntimeClient runtime, DeploymentLifecycle lifecycle, IEnvironmentProtector protector,
        IHostApplicationLifetime lifetime, ILogger<DeploymentLifecycle> logger, CancellationToken ct)
    {
        var identity = DeployEndpoints.IdentityOf(http);
        if (identity is null) return Results.Unauthorized();

        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId) return Results.NotFound();

        // Stopping needs no entitlement: anybody may always stop what they run. It needs the Runtime Manager.
        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is temporarily unavailable. Please try again. Your deployment was not changed.", statusCode: 503, title: "Runtime Manager unavailable");

        ct.ThrowIfCancellationRequested();
        var result = await lifecycle.StopAsync(id, identity.UserId, DeploymentActors.Owner, lifetime.ApplicationStopping);
        return await ResultAsync(result, id, repo, protector, logger);
    }

    private static async Task<IResult> StartAsync(
        string id, HttpContext http, IDeploymentRepository repo, IRuntimeClient runtime, CoreApiClient coreApi, DeploymentLifecycle lifecycle, IEnvironmentProtector protector,
        DomainService domains, IHostApplicationLifetime lifetime, ILogger<DeploymentLifecycle> logger, CancellationToken ct)
    {
        var identity = DeployEndpoints.IdentityOf(http);
        if (identity is null) return Results.Unauthorized();
        if (!identity.EmailVerified)
            return Results.Json(new ProblemDetails { Title = "Email not verified", Detail = "Please verify your email address before starting a deployment.", Status = 403 }, statusCode: 403);

        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId) return Results.NotFound();

        // Starting uses resources: the same access rule as a creation (a suspended account, or one without a plan, cannot), and the plan's CURRENT limits apply.
        var (entitlements, refusal) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, identity.UserId, "Your deployment was not started.", logger, ct);
        if (entitlements is null) return refusal!;

        // The resources it was saved with must fit the plan the owner has NOW (a downgrade while it was stopped): refused, never reduced, before anything is recorded.
        if (PlanLimits.SavedRefusal(deployment, entitlements, "started") is { } overPlan) return overPlan;

        if (!await runtime.IsAvailableAsync(ct))
            return Results.Problem("The deployment runtime is temporarily unavailable. Please try again. Your deployment was not started.", statusCode: 503, title: "Runtime Manager unavailable");

        ct.ThrowIfCancellationRequested();
        var result = await lifecycle.StartAsync(id, identity.UserId, DeploymentActors.Owner, entitlements, lifetime.ApplicationStopping);
        if (result is { Kind: LifecycleKind.Refused, Refusal: LifecycleBeginOutcome.ActiveLimitReached })
            return Results.Problem(DeployEndpoints.ActiveLimitDetail(entitlements.ActiveDeploymentLimit, "Your deployment is still stopped."), statusCode: 409, title: "Running deployment limit reached");
        if (result.Kind == LifecycleKind.Started) await domains.RestoreAfterStartAsync(id, CancellationToken.None);   // its custom domains are served again at once
        return await ResultAsync(result, id, repo, protector, logger);
    }

    /// <summary>The answer to a stop or a start, for an owner or an administrator: the deployment as it is now, or a problem that says what to do.</summary>
    internal static async Task<IResult> ResultAsync(LifecycleResult result, string id, IDeploymentRepository repo, IEnvironmentProtector protector, ILogger logger)
    {
        switch (result.Kind)
        {
            case LifecycleKind.Refused:
                return result.Refusal switch
                {
                    LifecycleBeginOutcome.NotFound => Results.NotFound(),
                    LifecycleBeginOutcome.NotActive => Results.Problem("This deployment has been deleted or is being deleted.", statusCode: 409, title: "Deployment deleted"),
                    LifecycleBeginOutcome.StillCreating => Results.Problem("This deployment is still being created. Try again in a moment.", statusCode: 409, title: "Deployment still starting"),
                    LifecycleBeginOutcome.NotStopped => Results.Problem("This deployment is not stopped. Use Restart to restart it.", statusCode: 409, title: "Deployment not stopped"),
                    LifecycleBeginOutcome.StillStopping => Results.Problem("This deployment is still being stopped. Try again in a moment.", statusCode: 409, title: "Deployment still stopping"),
                    LifecycleBeginOutcome.StoppedByAdmin => Results.Problem("This deployment was stopped by an administrator and cannot be started by its owner. Contact support.", statusCode: 403, title: "Stopped by an administrator"),
                    LifecycleBeginOutcome.ActiveLimitReached => Results.Problem("The plan's limit of running deployments is reached. Stop another deployment first. The deployment is still stopped.", statusCode: 409, title: "Running deployment limit reached"),
                    _ => Results.Problem("Another change of this deployment (an update, restart, stop or start) is still in progress. Check its status and try again.", statusCode: 409, title: "Deployment busy"),
                };

            case LifecycleKind.StopPending:
                return Results.Json(new { deploymentId = id, status = DeploymentRepository.StatusStopping, detail = "The stop is recorded and is being completed; the deployment stays stopped." }, statusCode: StatusCodes.Status202Accepted);

            case LifecycleKind.Deleted:
                return Results.Problem("The deployment was deleted while it was being started.", statusCode: 409, title: "Deployment deleted");

            case LifecycleKind.StartFailed:
                var status = result.RuntimeStatus switch
                {
                    System.Net.HttpStatusCode.UnprocessableEntity => 422,
                    System.Net.HttpStatusCode.BadGateway => 502,
                    System.Net.HttpStatusCode.ServiceUnavailable => 503,
                    System.Net.HttpStatusCode.Conflict => 409,
                    _ => 500,
                };
                return Results.Problem($"{result.Problem} The deployment is still stopped.", statusCode: status, title: "Start failed");
        }

        var now = await repo.GetAsync(id, CancellationToken.None);
        if (now is null) return Results.NotFound();
        return Results.Ok(DeployEndpoints.ResponseFor(now, Lifecycle.DisplayState(now), protector, logger));
    }

    private static async Task<IResult> DeploymentEventsAsync(string id, HttpContext http, IDeploymentRepository repo, IDeploymentEventStore events, [FromQuery] long? before, [FromQuery] int? limit, CancellationToken ct)
    {
        var identity = DeployEndpoints.IdentityOf(http);
        if (identity is null) return Results.Unauthorized();
        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId) return Results.NotFound();

        var list = await events.ListAsync(new DeploymentEventQuery { DeploymentId = id, UserId = identity.UserId, BeforeId = before, Limit = Math.Clamp(limit ?? 50, 1, 200) }, ct);
        return Results.Ok(list.Select(EventView.From));
    }

    /// <summary>The owner's NOTABLE events (failures, successful updates, stops, starts, recoveries) of the last 30 days, newest first; <c>after</c>: only those newer than that id.</summary>
    private static async Task<IResult> RecentEventsAsync(HttpContext http, IDeploymentEventStore events, TimeProvider time, [FromQuery] long? after, [FromQuery] int? limit, CancellationToken ct)
    {
        var identity = DeployEndpoints.IdentityOf(http);
        if (identity is null) return Results.Unauthorized();

        var list = await events.ListAsync(new DeploymentEventQuery
        {
            UserId = identity.UserId, Types = [.. DeploymentEventTypes.Notable], AfterId = after, Since = time.GetUtcNow().AddDays(-30), Limit = Math.Clamp(limit ?? 20, 1, 100),
        }, ct);
        return Results.Ok(list.Select(EventView.From));
    }
}

/// <summary>One history entry as callers see it. <c>severity</c>: error for failures, success for completed stops, starts, updates and recoveries, info otherwise.</summary>
public sealed record EventView(long Id, string DeploymentId, string DeploymentName, string Type, string Actor, string? Message, DateTimeOffset CreatedAt, string Severity)
{
    public static EventView From(DeploymentEvent e) => new(e.Id, e.DeploymentId, e.DeploymentName, e.Type, e.Actor, e.Message, e.CreatedAt,
        DeploymentEventTypes.Failures.Contains(e.Type) ? "error"
        : e.Type is DeploymentEventTypes.Updated or DeploymentEventTypes.Started or DeploymentEventTypes.Recovered or DeploymentEventTypes.Restarted or DeploymentEventTypes.Created ? "success"
        : e.Type is DeploymentEventTypes.RolledBack or DeploymentEventTypes.Stopped or DeploymentEventTypes.TakenDown ? "warning"
        : "info");
}
