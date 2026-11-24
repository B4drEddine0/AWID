using System.Text.Json;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// Deploy API endpoints, forwarded from the Gateway's <c>/api/deploy/*</c> proxy.
/// All requests arrive with trusted <c>X-Awid-*</c> identity headers injected by the Gateway.
/// </summary>
public static class DeployEndpoints
{
    public static void MapDeployApi(this WebApplication app)
    {
        var group = app.MapGroup("/api/deploy")
            .AddEndpointFilter<GatewayTokenAuthFilter>();

        group.MapPost("/deployments", CreateDeploymentAsync);
        group.MapPut("/deployments/{id}", UpdateDeploymentAsync);
        group.MapGet("/deployments", ListDeploymentsAsync);
        group.MapGet("/deployments/{id}", GetDeploymentAsync);
        group.MapDelete("/deployments/{id}", DeleteDeploymentAsync);
        group.MapGet("/deployments/{id}/logs", GetDeploymentLogsAsync);
    }

    /// <summary>The PID limit every deployment is started with (not user-selectable).</summary>
    internal const int RuntimePidsLimit = 128;

    private static async Task<IResult> CreateDeploymentAsync(
        CreateDeploymentRequest body,
        HttpContext http,
        CoreApiClient coreApi,
        IRuntimeClient runtime,
        DeletionConfirmer confirmer,
        IDeploymentRepository repo,
        IOptions<DeployOptions> options,
        ILogger<CreateDeploymentRequest> logger,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();
        if (!identity.EmailVerified) return Results.Forbid();

        // Validate at the boundary, before any record exists: the same field checks the Runtime Manager enforces (names, limits, image policy).
        // The owner is the authenticated user from the trusted gateway headers, in the canonical lower-case form the registry namespace uses.
        var ownerId = identity.UserId.ToString("D");
        var problems = RequestValidator.ValidateFields(body.Name, body.Port, body.ImageRef, ownerId, body.MemoryMb, body.CpuCores, body.DiskMb,
            RuntimePidsLimit, body.HealthCheckPath, body.EnvVars, new RuntimeOptions { AcrHostname = options.Value.AcrHostname });
        if (problems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [.. problems] }, title: "Invalid deployment request", statusCode: 400);

        var entitlements = await coreApi.GetEntitlementsAsync(identity.UserId, ct);
        if (entitlements is null)
        {
            return Results.Json(new ProblemDetails
            {
                Title = "Beta access required",
                Detail = "Deploy is currently in private beta. Request access at awid.tech/deploy.",
                Status = 403,
            }, statusCode: 403);
        }

        var deploymentId = Guid.NewGuid().ToString("N");
        var publicUrl = $"https://{body.Name}.{options.Value.PublicDomain}";

        var record = new Deployment
        {
            DeploymentId = deploymentId,
            UserId = identity.UserId,
            Name = body.Name,
            ImageRef = body.ImageRef,
            PublicUrl = publicUrl,
            Status = DeploymentRepository.StatusStarting,
            CreatedAt = DateTimeOffset.UtcNow,
            Port = body.Port,
            MemoryMb = Math.Min(body.MemoryMb, entitlements.MaxMemoryMb),
            CpuCores = Math.Min(body.CpuCores, entitlements.MaxCpuCores),
            DiskMb = Math.Min(body.DiskMb, entitlements.MaxDiskMb),
            HealthCheckPath = body.HealthCheckPath,
            EnvVarsJson = JsonSerializer.Serialize(body.EnvVars),
        };

        // Atomic limit check + insert (REPEATABLE READ transaction in TryCreateAsync).
        var created = await repo.TryCreateAsync(record, entitlements.MaxDeployments, ct);
        if (!created)
        {
            return Results.Json(new ProblemDetails
            {
                Title = "Deployment limit reached",
                Detail = $"You have reached your limit of {entitlements.MaxDeployments} deployment(s). Delete an existing deployment to create a new one.",
                Status = 409,
            }, statusCode: 409);
        }

        // Start the container. Whatever fails, the deployment is TERMINAL and stops counting against the limit at once; any remnant the Runtime
        // Manager may have created (a start can finish after the caller gave up) is removed through the durable, confirmed-delete mechanism.
        try
        {
            if (!await runtime.IsAvailableAsync(ct))
            {
                await FailStartAsync(repo, confirmer, deploymentId, "Runtime Manager unavailable", logger);
                return Results.Json(new ProblemDetails
                {
                    Title = "Runtime Manager unavailable",
                    Detail = "The deployment runtime is temporarily unavailable. Please try again.",
                    Status = 503,
                }, statusCode: 503);
            }

            var startRequest = new StartRequest
            {
                DeploymentId = deploymentId,
                DeploymentName = body.Name,
                ImageRef = body.ImageRef,
                OwnerId = ownerId,   // the authenticated, server-side user ID: never a client-supplied value
                Port = record.Port,
                MemoryMb = record.MemoryMb,
                CpuCores = record.CpuCores,
                DiskMb = record.DiskMb,
                PidsLimit = RuntimePidsLimit,
                HealthCheckPath = record.HealthCheckPath,
                EnvVars = body.EnvVars,
            };

            var startResponse = await runtime.StartAsync(startRequest, ct);

            // The user may have deleted the deployment while it was starting (it is listed from the moment its row exists). That delete asked the Runtime
            // Manager and may have been answered BEFORE this start reached it ("nothing there", confirmed); the start then created the deployment anyway.
            // The delete's intent is in the database, so look again now that the start has finished and ask the Runtime Manager to remove it again.
            var after = await repo.GetAsync(deploymentId, CancellationToken.None);
            if (after is null || after.StoppedAt is not null)
            {
                logger.LogWarning("Deployment {DeploymentId} was deleted while it was starting; asking the Runtime Manager to remove what the start created.", deploymentId);
                using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await confirmer.TryConfirmAsync(deploymentId, bounded.Token);
                return Results.Problem("The deployment was deleted while it was starting.", statusCode: 409, title: "Deployment deleted");
            }

            // The record says what is really running: the limits Docker verifiably applied (the Runtime Manager clamps to its maxima).
            if (startResponse.AppliedMemoryMb > 0 && startResponse.AppliedDiskMb > 0 && startResponse.AppliedCpuCores > 0)
                await repo.UpdateAppliedLimitsAsync(deploymentId, startResponse.AppliedMemoryMb, startResponse.AppliedCpuCores, startResponse.AppliedDiskMb, ct);

            await repo.UpdateStatusAsync(deploymentId, DeploymentRepository.StatusStarting, null, ct);
            await repo.MarkCreationCompletedAsync(deploymentId, DateTimeOffset.UtcNow, ct);   // the first start is over: from now on the deployment can be updated

            logger.LogInformation("User {UserId} created deployment {DeploymentId} ({Name}) → {Url}",
                identity.UserId, deploymentId, body.Name, startResponse.PublicUrl);

            return Results.Created($"/api/deploy/deployments/{deploymentId}", WithConfiguration(new DeploymentResponse
            {
                DeploymentId = deploymentId,
                Name = body.Name,
                PublicUrl = startResponse.PublicUrl,
                Status = "starting",
                CreatedAt = record.CreatedAt,
            }, record));
        }
        catch (RuntimeException ex)
        {
            logger.LogError(ex, "Runtime Manager failed to start deployment {DeploymentId} for user {UserId}", deploymentId, identity.UserId);
            await FailStartAsync(repo, confirmer, deploymentId, ex.Message, logger);

            // A refusal the user can act on (an image that is not acceptable, no capacity) is said; everything else stays generic.
            return ex.StatusCode switch
            {
                System.Net.HttpStatusCode.UnprocessableEntity => Results.Problem(ex.Detail ?? "The image is not acceptable.", statusCode: 422, title: "Deployment refused"),
                System.Net.HttpStatusCode.BadGateway => Results.Problem("The image could not be pulled from the registry. Check that it exists in your namespace and the digest is correct.", statusCode: 502, title: "Image pull failed"),
                System.Net.HttpStatusCode.ServiceUnavailable => Results.Problem("The deployment runtime cannot take a new deployment right now. Please try again later.", statusCode: 503, title: "Runtime unavailable"),
                System.Net.HttpStatusCode.Conflict => Results.Problem("That name is already in use.", statusCode: 409, title: "Name unavailable"),
                _ => Results.Problem("Failed to start deployment. Please try again.", statusCode: 500),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
        {
            // Anything else, including the caller going away in the middle of the start: the Runtime Manager may or may not have started something.
            // The row is made terminal and the cleanup is durable, so nothing is left running behind a record that says it is gone.
            logger.LogError(ex, "Starting deployment {DeploymentId} for user {UserId} failed unexpectedly", deploymentId, identity.UserId);
            await FailStartAsync(repo, confirmer, deploymentId, "The start did not complete.", logger);
            if (ex is OperationCanceledException) throw;
            return Results.Problem("Failed to start deployment. Please try again.", statusCode: 500);
        }
    }

    /// <summary>
    /// A start failed: the deployment becomes terminal (status failed, no longer counted) and the Runtime Manager is asked to clean up. The request is
    /// recorded first and survives a crash; the confirmation is attempted now and, if it does not come, by <see cref="DeletionRetryService"/>.
    /// Uses no request cancellation token: the cleanup must happen even when the caller has gone.
    /// </summary>
    private static async Task FailStartAsync(IDeploymentRepository repo, DeletionConfirmer confirmer, string deploymentId, string reason, ILogger logger)
    {
        // Two independent steps: a database that cannot record the failure must not stop the Runtime Manager from being asked to remove what the start
        // may have created (the orphan sweep would find it later, but later is a deployment running with no record).
        try
        {
            await repo.RequestDeletionAsync(deploymentId, DateTimeOffset.UtcNow, DeploymentRepository.StatusFailed, Truncate(reason, 2000), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record the failed start of {DeploymentId}; asking the Runtime Manager to clean up anyway.", deploymentId);
        }

        try
        {
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await confirmer.TryConfirmAsync(deploymentId, bounded.Token);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The cleanup of the failed start of {DeploymentId} could not be requested; the reconciliation will find it.", deploymentId);
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    /// <summary>The response with the deployment's configuration (see <see cref="DeploymentResponse"/>). While an update is in progress the row already holds the NEW configuration (the status says "updating").</summary>
    private static DeploymentResponse WithConfiguration(DeploymentResponse response, Deployment d) => response with
    {
        ImageRef = d.ImageRef, Port = d.Port, MemoryMb = d.MemoryMb, CpuCores = d.CpuCores, DiskMb = d.DiskMb, HealthCheckPath = d.HealthCheckPath,
        EnvVarNames = EnvironmentNames(d.EnvVarsJson),
    };

    /// <summary>The names, sorted, of the environment variables in the stored JSON; never a value. Unreadable JSON has no names.</summary>
    private static string[] EnvironmentNames(string json)
    {
        try { return (JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []).Keys.Order(StringComparer.Ordinal).ToArray(); }
        catch (JsonException) { return []; }
    }

    /// <summary>
    /// Updates a deployment in place: the same ID, name and public URL, a new image and configuration. The request is the creation request (the same fields, the same validation, the
    /// same entitlement clamping); the name must be the deployment's own (names are immutable). The previous configuration is kept until the update has succeeded, a failed update
    /// restores it, and a failed update never deletes the deployment or frees its slot: only <see cref="DeleteDeploymentAsync"/> does. 200: the new version runs (it may still be
    /// starting). Every failure says that the previous version is (being) restored; 409 also for a deployment that is still being created, already being updated, or deleted.
    /// The work after the update has begun runs to its end even when the caller goes away (a 30-second proxy timeout must not leave an update half done): look at the status.
    /// </summary>
    private static async Task<IResult> UpdateDeploymentAsync(
        string id,
        CreateDeploymentRequest body,
        HttpContext http,
        CoreApiClient coreApi,
        IRuntimeClient runtime,
        IDeploymentRepository repo,
        DeploymentUpdater updater,
        IOptions<DeployOptions> options,
        IHostApplicationLifetime lifetime,
        ILogger<CreateDeploymentRequest> logger,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();
        if (!identity.EmailVerified)
        {
            // Explicit: Results.Forbid() needs an authentication scheme, which this service does not have (it would answer 500).
            return Results.Json(new ProblemDetails { Title = "Email not verified", Detail = "Please verify your email address before updating a deployment.", Status = 403 }, statusCode: 403);
        }

        // The same field checks as a creation, before anything is read or written.
        var ownerId = identity.UserId.ToString("D");
        var problems = RequestValidator.ValidateFields(body.Name, body.Port, body.ImageRef, ownerId, body.MemoryMb, body.CpuCores, body.DiskMb,
            RuntimePidsLimit, body.HealthCheckPath, body.EnvVars, new RuntimeOptions { AcrHostname = options.Value.AcrHostname });
        if (problems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [.. problems] }, title: "Invalid deployment request", statusCode: 400);

        // Somebody else's deployment is indistinguishable from none.
        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId)
            return Results.NotFound();

        if (!string.Equals(body.Name, deployment.Name, StringComparison.Ordinal))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = [$"The name of a deployment cannot be changed (it is '{deployment.Name}'). Create a new deployment to use another name."] },
                title: "Invalid deployment request", statusCode: 400);
        }

        var entitlements = await coreApi.GetEntitlementsAsync(identity.UserId, ct);
        if (entitlements is null)
        {
            return Results.Json(new ProblemDetails
            {
                Title = "Beta access required",
                Detail = "Deploy is currently in private beta. Request access at awid.tech/deploy.",
                Status = 403,
            }, statusCode: 403);
        }

        // Checked BEFORE the update begins: an unreachable Runtime Manager is refused with nothing recorded.
        if (!await runtime.IsAvailableAsync(ct))
        {
            return Results.Json(new ProblemDetails
            {
                Title = "Runtime Manager unavailable",
                Detail = "The deployment runtime is temporarily unavailable. Please try again. Your deployment was not changed.",
                Status = 503,
            }, statusCode: 503);
        }

        ct.ThrowIfCancellationRequested();   // the last point at which the caller can still say no

        var next = new DeploymentConfig(
            body.ImageRef, body.Port,
            Math.Min(body.MemoryMb, entitlements.MaxMemoryMb), Math.Min(body.CpuCores, entitlements.MaxCpuCores), Math.Min(body.DiskMb, entitlements.MaxDiskMb),
            body.HealthCheckPath, JsonSerializer.Serialize(body.EnvVars));

        // From here on the update runs to its end whatever the caller does; only the shutdown of this process interrupts it.
        var outcome = await updater.UpdateAsync(identity.UserId, id, deployment.Name, next, lifetime.ApplicationStopping);

        switch (outcome.Kind)
        {
            case UpdateKind.Updated:
                logger.LogInformation("User {UserId} updated deployment {DeploymentId} ({Name}) → {Url}", identity.UserId, id, deployment.Name, deployment.PublicUrl);
                var updated = await repo.GetAsync(id, CancellationToken.None);   // for the time the update was recorded; the row read above is from before it
                return Results.Ok(WithConfiguration(new DeploymentResponse
                {
                    DeploymentId = id,
                    Name = deployment.Name,
                    PublicUrl = deployment.PublicUrl,
                    Status = "starting",
                    CreatedAt = deployment.CreatedAt,
                    UpdatedAt = updated?.UpdatedAt,
                }, updated ?? deployment));

            case UpdateKind.Refused:
                return outcome.Begin switch
                {
                    UpdateBeginOutcome.NotFound => Results.NotFound(),
                    UpdateBeginOutcome.NotActive => Results.Problem("This deployment has been deleted or is being deleted.", statusCode: 409, title: "Deployment deleted"),
                    UpdateBeginOutcome.StillCreating => Results.Problem("This deployment is still being created. Try again in a moment.", statusCode: 409, title: "Deployment still starting"),
                    _ => Results.Problem("Another update of this deployment is still in progress. Check its status and try again.", statusCode: 409, title: "Update in progress"),
                };

            case UpdateKind.Deleted:
                return Results.Problem("The deployment was deleted while it was being updated.", statusCode: 409, title: "Deployment deleted");

            case UpdateKind.Unresolved:
                logger.LogError(outcome.Failure, "Update of deployment {DeploymentId} for user {UserId} could not be resolved yet.", id, identity.UserId);
                return Results.Problem("The update did not finish. The previous version is being restored automatically; check the deployment's status.", statusCode: 500, title: "Update did not finish");
        }

        // A failure the Runtime Manager answered (or none): the user is told what they can act on, and what became of the running version.
        var ex = outcome.Failure as RuntimeException;
        var restored = outcome.Kind switch
        {
            UpdateKind.NothingChanged => "Your deployment was not changed.",
            UpdateKind.RolledBack => "Your previous version was restored and is running.",
            _ => "Your previous version could not be restored yet; it is being retried automatically. Check the deployment's status.",
        };
        var (status, title, detail) = ex?.StatusCode switch
        {
            System.Net.HttpStatusCode.UnprocessableEntity => (422, "Update refused", ex.Detail ?? "The image is not acceptable."),
            System.Net.HttpStatusCode.BadGateway => (502, "Image pull failed", "The image could not be pulled from the registry. Check that it exists in your namespace and the digest is correct."),
            System.Net.HttpStatusCode.ServiceUnavailable => (503, "Runtime unavailable", "The deployment runtime cannot take this update right now. Please try again later."),
            System.Net.HttpStatusCode.Conflict => (409, "Deployment busy", "The deployment is being changed by something else. Please try again."),
            System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed => (409, "Deployment not running", "The runtime does not hold this deployment right now, so it cannot be updated."),
            _ => (500, "Update failed", "The update failed. Please try again."),
        };
        return Results.Problem($"{detail} {restored}", statusCode: status, title: title);
    }

    private static async Task<IResult> ListDeploymentsAsync(
        HttpContext http,
        IDeploymentRepository repo,
        IRuntimeClient runtime,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();

        var deployments = await repo.GetForUserAsync(identity.UserId, ct);

        var responses = new List<DeploymentResponse>(deployments.Count);
        foreach (var d in deployments)
        {
            // Fetch live status from Runtime; fall back to persisted status if unavailable.
            string status = d.Status;
            try
            {
                var runtimeStatus = await runtime.GetStatusAsync(d.DeploymentId, ct);
                if (runtimeStatus is not null)
                    status = runtimeStatus.Status.ToString().ToLowerInvariant();
            }
            catch { /* use persisted status */ }

            // While an update runs, what the Runtime Manager reports (a container being replaced) is not the deployment's status.
            if (d.UpdateStartedAt is not null) status = DeploymentRepository.StatusUpdating;

            responses.Add(WithConfiguration(new DeploymentResponse
            {
                DeploymentId = d.DeploymentId,
                Name = d.Name,
                PublicUrl = d.PublicUrl,
                Status = status,
                CreatedAt = d.CreatedAt,
                UpdatedAt = d.UpdatedAt,
            }, d));
        }

        return Results.Ok(responses);
    }

    private static async Task<IResult> GetDeploymentAsync(
        string id,
        HttpContext http,
        IDeploymentRepository repo,
        IRuntimeClient runtime,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();

        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId)
            return Results.NotFound();

        string status = deployment.Status;
        string? lastError = deployment.LastError;
        int? restartCount = deployment.RestartCount;

        // A deployment that is no longer wanted (deleting, failed, stopped) is reported from the record: the Runtime Manager may still be tearing it down,
        // and a container that is about to be removed must not make a deleted deployment look alive.
        if (deployment.StoppedAt is null)
        try
        {
            var runtimeStatus = await runtime.GetStatusAsync(id, ct);
            if (runtimeStatus is not null)
            {
                status = runtimeStatus.Status.ToString().ToLowerInvariant();
                lastError = runtimeStatus.LastError;
                restartCount = runtimeStatus.RestartCount;
            }
        }
        catch { /* use persisted values */ }

        if (deployment.UpdateStartedAt is not null && deployment.StoppedAt is null) status = DeploymentRepository.StatusUpdating;

        return Results.Ok(WithConfiguration(new DeploymentResponse
        {
            DeploymentId = id,
            Name = deployment.Name,
            PublicUrl = deployment.PublicUrl,
            Status = status,
            CreatedAt = deployment.CreatedAt,
            UpdatedAt = deployment.UpdatedAt,
            RestartCount = restartCount,
            LastError = lastError,
        }, deployment));
    }

    private static async Task<IResult> GetDeploymentLogsAsync(
        string id,
        HttpContext http,
        IDeploymentRepository repo,
        IRuntimeClient runtime,
        [Microsoft.AspNetCore.Mvc.FromQuery] int? tail,
        CancellationToken ct)
    {
        // Omitted (or non-positive) tail: the default of 100 lines; capped at 5000.
        var lines = tail is > 0 ? Math.Min(tail.Value, 5000) : 100;

        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();

        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId)
            return Results.NotFound();

        var logs = await runtime.GetLogsAsync(id, lines, ct);
        if (logs is null)
            return Results.NotFound();

        return Results.Text(logs, "text/plain");
    }

    /// <summary>
    /// Deletes a deployment. The INTENT is recorded first, durably (StoppedAt; the row now stops counting against the limit), then the Runtime Manager is asked
    /// to tear it down. 204: the Runtime Manager confirmed (the container, route and network are gone). 202: the delete is recorded and WILL be completed -
    /// the Runtime Manager did not answer, or answered with an error - and <see cref="DeletionRetryService"/> retries until it confirms. A repeated DELETE
    /// retries too; it never returns "done" while the teardown is unconfirmed.
    /// </summary>
    private static async Task<IResult> DeleteDeploymentAsync(
        string id,
        HttpContext http,
        IDeploymentRepository repo,
        DeletionConfirmer confirmer,
        ILogger<DeploymentRepository> logger,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();

        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId)
            return Results.NotFound();

        // Confirmed earlier: nothing left to do.
        if (deployment.DeleteConfirmedAt.HasValue)
            return Results.NoContent();

        // Record the intent first (idempotent; survives a crash between this write and the Runtime Manager call, because the retry loop picks it up).
        await repo.RequestDeletionAsync(id, DateTimeOffset.UtcNow, DeploymentRepository.StatusDeleting, null, ct);

        if (await confirmer.TryConfirmAsync(id, ct))
        {
            logger.LogInformation("User {UserId} deleted deployment {DeploymentId}", identity.UserId, id);
            return Results.NoContent();
        }

        logger.LogWarning("Deletion of {DeploymentId} recorded for user {UserId}; the Runtime Manager has not confirmed it yet and it will be retried.", id, identity.UserId);
        return Results.Json(new { deploymentId = id, status = DeploymentRepository.StatusDeleting }, statusCode: StatusCodes.Status202Accepted);
    }

    private static RequestIdentity? ExtractIdentity(HttpContext http)
    {
        if (!http.Request.Headers.TryGetValue("X-Awid-User-Id", out var userIdHeader)
            || !Guid.TryParse(userIdHeader, out var userId))
        {
            return null;
        }

        var email = http.Request.Headers["X-Awid-Email"].ToString();
        var emailVerified = http.Request.Headers["X-Awid-Email-Verified"].ToString()
            .Equals("true", StringComparison.OrdinalIgnoreCase);

        return new RequestIdentity(userId, email, emailVerified);
    }

    private sealed record RequestIdentity(Guid UserId, string Email, bool EmailVerified);
}

// ---- Request/Response types -----------------------------------------------------------

public sealed record CreateDeploymentRequest
{
    public required string Name { get; init; }
    public required string ImageRef { get; init; }
    public int Port { get; init; } = 8080;
    public int MemoryMb { get; init; } = 256;
    public double CpuCores { get; init; } = 0.25;
    public int DiskMb { get; init; } = 512;
    public string HealthCheckPath { get; init; } = "/health";
    public IReadOnlyDictionary<string, string> EnvVars { get; init; } = new Dictionary<string, string>();
}

public sealed record DeploymentResponse
{
    public required string DeploymentId { get; init; }
    public required string Name { get; init; }
    public required string PublicUrl { get; init; }
    public required string Status { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// When the last in-place update COMPLETED (null until the first one). It changes only when an update succeeds - not when one begins, fails or is rolled back - so a client that
    /// lost the answer to its update (a timeout) can tell, once the status is no longer "updating", whether its update took effect: this value moved.
    /// </summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    public int? RestartCount { get; init; }
    public string? LastError { get; init; }

    // What the deployment is configured to run: read-only, so that a client can show the resources and prefill an update (which replaces the whole configuration).
    // The values of the environment variables are secrets and are NEVER returned; only their names are.
    public string? ImageRef { get; init; }
    public int? Port { get; init; }
    public int? MemoryMb { get; init; }
    public double? CpuCores { get; init; }
    public int? DiskMb { get; init; }
    public string? HealthCheckPath { get; init; }
    public IReadOnlyList<string>? EnvVarNames { get; init; }
}
