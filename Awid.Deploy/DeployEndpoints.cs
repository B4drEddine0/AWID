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
        group.MapPost("/deployments/{id}/restart", RestartDeploymentAsync);
        group.MapGet("/limits", GetLimitsAsync);   // what the caller's plan allows each deployment: the CLI checks awid.toml against it before a build
        AddressEndpoints.Map(group);   // the subdomain it is served at
        BuildEndpoints.Map(group);     // build variables, image builds, the saved source
        EnvironmentApi.Map(group);   // GET and POST /deployments/{id}/env: names and plain values, and one atomic, health-checked change
        LifecycleEndpoints.Map(group);
        DomainEndpoints.Map(group);   // custom domains: GET/POST /deployments/{id}/domains, GET/DELETE .../{domainId}, POST .../{domainId}/verify   // POST /deployments/{id}/stop|start (never a delete), GET /deployments/{id}/events and /events (the activity history)
        group.MapGet("/registry", GetRegistryAsync);

        // The operator's way to take a deployment down. Deliberately NOT under /api/deploy: the Gateway's user proxy only forwards that prefix, so no user request can reach it.
        // It also needs the service token (like everything here) AND the marker header only the Gateway's operator endpoint sets (see OperatorTakedown).
        app.MapDelete("/api/operator/deployments/{idOrName}", OperatorTakedownAsync)
            .AddEndpointFilter<GatewayTokenAuthFilter>();

        // The administration dashboard's reads and actions (the Gateway's /api/admin endpoints, which authenticate and authorize the administrator, are the only caller).
        AdminEndpoints.Map(app);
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
        IEnvironmentProtector protector,
        IOptions<DeployOptions> options,
        DeploymentHistory history,
        ILogger<CreateDeploymentRequest> logger,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();
        if (!identity.EmailVerified) return Results.Forbid();
        body = body with { ImageRef = new RegistryAlias(options).ToInternal(body.ImageRef) };

        // Validate at the boundary, before any record exists: the same field checks the Runtime Manager enforces (names, limits, image policy).
        // The owner is the authenticated user from the trusted gateway headers, in the canonical lower-case form the registry namespace uses.
        var ownerId = identity.UserId.ToString("D");
        var problems = RequestValidator.ValidateFields(body.Name, body.Port, body.ImageRef, ownerId, body.MemoryMb, body.CpuCores, body.DiskMb,
            RuntimePidsLimit, body.HealthCheckPath, body.EnvVars, new RuntimeOptions { AcrHostname = options.Value.AcrHostname });
        if (problems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [.. problems] }, title: "Invalid deployment request", statusCode: 400);

        var buildProblems = BuildVariableMeta.Validate(body.BuildVariables);
        if (buildProblems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["buildVariables"] = [.. buildProblems] }, title: "Invalid deployment request", statusCode: 400);

        var (entitlements, refusal) = await LookupEntitlementsAsync(coreApi, identity.UserId, "Nothing was created.", logger, ct);
        if (entitlements is null) return refusal!;

        // The plan's per-deployment ceilings: a request above them is refused, never silently reduced (the record must say what runs).
        if (PlanLimits.Refusal(body.MemoryMb, body.CpuCores, body.DiskMb, entitlements, "Nothing was created.") is { } overPlan) return overPlan;

        // An omitted environment is an empty one. Protected BEFORE any record exists: if that is not possible nothing is stored, and nothing is stored in the clear.
        var environment = body.EnvVars ?? new Dictionary<string, string>();
        string storedEnvironment;
        try { storedEnvironment = protector.Protect(environment); }
        catch (EnvironmentProtectionException ex)
        {
            logger.LogError(ex, "The environment of a new deployment for user {UserId} could not be protected; nothing was created.", identity.UserId);
            return EnvironmentUnavailable("Nothing was created.");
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
            MemoryMb = body.MemoryMb,   // within the plan (checked above)
            CpuCores = body.CpuCores,
            DiskMb = body.DiskMb,
            HealthCheckPath = body.HealthCheckPath,
            EnvVarsJson = storedEnvironment,
            BuildVarsJson = BuildVariableMeta.Serialize(body.BuildVariables),
        };

        // Atomic limit and name check + insert (one transaction under a per-user lock in TryCreateAsync): the saved-projects count (running and stopped) and the
        // active count (running) are both checked; a new deployment counts against both. Nothing existing is stopped or deleted to make room.
        CreateOutcome created;
        try
        {
            created = await repo.TryCreateAsync(record, entitlements.SavedProjectLimit, entitlements.ActiveDeploymentLimit, ct);
        }
        catch (AddressInUseException)
        {
            return Results.Problem($"'{body.Name}.{options.Value.PublicDomain}' is already in use. Choose another name. Nothing was created.", statusCode: 409, title: "Name unavailable");
        }
        catch (DeploymentNameInUseException)
        {
            return Results.Problem($"You already have a deployment named '{body.Name}'. Update it (awid deploy push), or delete it first and create the new one.", statusCode: 409, title: "Name already in use");
        }

        if (created == CreateOutcome.SavedProjectLimitReached)
        {
            return Results.Json(new ProblemDetails
            {
                Title = "Deployment limit reached",
                Detail = $"Your plan keeps up to {Plural(entitlements.SavedProjectLimit, "deployment")} (running or stopped), and you have reached it. Delete a deployment you no longer need, or upgrade your plan. Nothing was created.",
                Status = 409,
            }, statusCode: 409);
        }

        if (created == CreateOutcome.ActiveDeploymentLimitReached)
        {
            return Results.Json(new ProblemDetails
            {
                Title = "Running deployment limit reached",
                Detail = ActiveLimitDetail(entitlements.ActiveDeploymentLimit, "Nothing was created."),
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
                EnvVars = environment,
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
            await history.RecordAsync(record, DeploymentEventTypes.Created, DeploymentActors.Owner);

            return Results.Created($"/api/deploy/deployments/{deploymentId}", WithConfiguration(new DeploymentResponse
            {
                DeploymentId = deploymentId,
                Name = body.Name,
                PublicUrl = startResponse.PublicUrl,
                Status = "starting",
                CreatedAt = record.CreatedAt,
            }, record, protector, logger));
        }
        catch (RuntimeException ex)
        {
            logger.LogError(ex, "Runtime Manager failed to start deployment {DeploymentId} for user {UserId}", deploymentId, identity.UserId);
            await FailStartAsync(repo, confirmer, deploymentId, ex.Message, logger);
            await history.RecordAsync(record, DeploymentEventTypes.CreateFailed, DeploymentActors.Owner, DeploymentLifecycle.StartProblem(ex));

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
            await history.RecordAsync(record, DeploymentEventTypes.CreateFailed, DeploymentActors.Owner, "The start did not complete.");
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
    private static DeploymentResponse WithConfiguration(DeploymentResponse response, Deployment d, IEnvironmentProtector protector, ILogger logger) => response with
    {
        ImageRef = d.ImageRef, Port = d.Port, MemoryMb = d.MemoryMb, CpuCores = d.CpuCores, DiskMb = d.DiskMb, HealthCheckPath = d.HealthCheckPath,
        EnvVarNames = EnvironmentNames(protector, d, logger),
        BuildVariables = BuildVariableMeta.Parse(d.BuildVarsJson),
    };

    /// <summary>
    /// The names, sorted, of the environment variables; never a value. When the stored environment cannot be opened (a lost or wrong key ring) the names are UNKNOWN: null, not an
    /// empty list that would say there are none. One unreadable deployment never fails a listing.
    /// </summary>
    private static string[]? EnvironmentNames(IEnvironmentProtector protector, Deployment d, ILogger logger)
    {
        try { return protector.Names(d.EnvVarsJson); }
        catch (EnvironmentProtectionException ex)
        {
            logger.LogError(ex, "The stored environment of deployment {DeploymentId} cannot be read; its variable names are not reported.", d.DeploymentId);
            return null;
        }
    }

    /// <summary>
    /// Asks the Core what this user may deploy. Two different refusals, never confused: the Core ANSWERED that there is no access (403 "Paid plan required", or "Payment required"
    /// for a failed renewal, or "Account suspended": the user's account), or the
    /// access could not be checked (503 "Access could not be checked": a wrong service secret, the internal API off, the Core down - the platform's problem, logged with its cause).
    /// A lookup that fails never grants access.
    /// </summary>
    /// <summary>"1 deployment", "3 deployments".</summary>
    internal static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>Why a creation or a start was refused at the plan's limit of RUNNING deployments, and what the user can do. <paramref name="outcome"/>: what did (not) happen.</summary>
    internal static string ActiveLimitDetail(int limit, string outcome) =>
        $"Your plan runs up to {Plural(limit, "deployment")} at a time, and that many are running or starting. Stop one (awid deploy stop) to make room, or upgrade your plan. {outcome}";

    internal static async Task<(DeployEntitlements? Entitlements, IResult? Refusal)> LookupEntitlementsAsync(
        CoreApiClient coreApi, Guid userId, string consequence, ILogger logger, CancellationToken ct)
    {
        try
        {
            var (entitlements, access) = await coreApi.GetEntitlementsWithAccessAsync(userId, ct);
            if (entitlements is not null) return (entitlements, null);
            return (null, Results.Json(NoAccess(access, consequence), statusCode: 403));
        }
        catch (Exception ex) when (ex is CoreApiException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogError(ex, "Access of user {UserId} could not be checked with the Core: {Reason}", userId, ex is CoreApiException ? ex.Message : "the Core could not be reached or did not answer in time.");
            return (null, Results.Json(new ProblemDetails
            {
                Title = "Access could not be checked",
                Detail = $"The platform could not check your access right now. {consequence} This is a problem of the platform, not of your account: try again later.",
                Status = 503,
            }, statusCode: 503));
        }
    }

    /// <summary>Why an account without a Deploy entitlement cannot deploy (<paramref name="access"/>: "suspended", "payment_due", or anything else = no paid plan), as a 403 problem.</summary>
    internal static ProblemDetails NoAccess(string? access, string consequence) => access switch
    {
        "suspended" => new ProblemDetails
        {
            Title = "Account suspended",
            Detail = $"Your account is suspended, so deployments cannot be created, changed or started. {consequence} Your existing data is kept; contact support.",
            Status = 403,
        },
        "payment_due" => new ProblemDetails
        {
            Title = "Payment required",
            Detail = $"The last payment for your plan did not go through, so AWID Deploy is paused for your account: nothing can be created, started, restarted or changed. {consequence} " +
                     "Update your payment method with the payment provider (Plans and billing in the dashboard); access comes back by itself once the payment is confirmed. " +
                     "Running deployments are stopped after a grace period, never deleted.",
            Status = 403,
        },
        _ => new ProblemDetails
        {
            Title = "Paid plan required",
            Detail = $"AWID Deploy needs an active Starter, Pro or Business plan, and your account has none. {consequence} Choose a plan in the dashboard (Plans and billing); see the plans at awid.dev/#pricing.",
            Status = 403,
        },
    };

    /// <summary>
    /// <c>GET /api/deploy/limits</c>: what the caller's plan allows one deployment (and how many), from the same entitlement decision every creation and update is checked against.
    /// 200 for any account the Core answers for: <c>access</c> "subscription" with the limits, or another access with <c>limits</c> null and <c>detail</c> saying why nothing can be
    /// deployed (the words a creation would be refused with). Read-only; a client's own check is a convenience, the creation and update endpoints stay the authority.
    /// </summary>
    private static async Task<IResult> GetLimitsAsync(HttpContext http, CoreApiClient coreApi, ILogger<CreateDeploymentRequest> logger, CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();
        try
        {
            var (entitlements, access) = await coreApi.GetEntitlementsWithAccessAsync(identity.UserId, ct);
            if (entitlements is null)
            {
                var refusal = NoAccess(access, "Nothing can be deployed.");
                return Results.Ok(new { access = access ?? "none", plan = (string?)null, planName = (string?)null, limits = (object?)null, title = refusal.Title, detail = refusal.Detail });
            }
            return Results.Ok(new
            {
                access = access ?? "subscription", plan = entitlements.Plan, planName = entitlements.PlanName,
                limits = new
                {
                    maxMemoryMb = entitlements.MaxMemoryMb, maxCpuCores = entitlements.MaxCpuCores, maxDiskMb = entitlements.MaxDiskMb,
                    maxActiveDeployments = entitlements.ActiveDeploymentLimit, maxSavedProjects = entitlements.SavedProjectLimit, maxCustomDomains = entitlements.CustomDomainLimit,
                },
                title = (string?)null, detail = (string?)null,
            });
        }
        catch (Exception ex) when (ex is CoreApiException or HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogError(ex, "The limits of user {UserId} could not be read from the Core.", identity.UserId);
            return Results.Problem("The platform could not check your plan right now. Try again later.", statusCode: 503, title: "Access could not be checked");
        }
    }

    private static IResult EnvironmentUnavailable(string consequence) =>
        Results.Problem($"The environment variables could not be protected or read, so the request was not carried out. {consequence} This is a problem of the platform: try again later.", statusCode: 500, title: "Environment unavailable");

    /// <summary>
    /// Updates a deployment in place: the same ID, name and public URL, a new image and configuration. The request is the creation request (the same fields, the same validation, the
    /// same refusal above the plan's limits); the name must be the deployment's own (names are immutable). The previous configuration is kept until the update has succeeded, a failed update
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
        IEnvironmentProtector protector,
        IOptions<DeployOptions> options,
        IHostApplicationLifetime lifetime,
        DeploymentHistory history,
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
        body = body with { ImageRef = new RegistryAlias(options).ToInternal(body.ImageRef) };

        // The same field checks as a creation, before anything is read or written.
        var ownerId = identity.UserId.ToString("D");
        var problems = RequestValidator.ValidateFields(body.Name, body.Port, body.ImageRef, ownerId, body.MemoryMb, body.CpuCores, body.DiskMb,
            RuntimePidsLimit, body.HealthCheckPath, body.EnvVars, new RuntimeOptions { AcrHostname = options.Value.AcrHostname });
        if (problems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [.. problems] }, title: "Invalid deployment request", statusCode: 400);

        var buildUpdateProblems = BuildVariableMeta.Validate(body.BuildVariables);
        if (buildUpdateProblems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["buildVariables"] = [.. buildUpdateProblems] }, title: "Invalid deployment request", statusCode: 400);

        // Somebody else's deployment is indistinguishable from none.
        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId)
            return Results.NotFound();

        if (!string.Equals(body.Name, deployment.Name, StringComparison.Ordinal))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = [$"The name of a deployment cannot be changed (it is '{deployment.Name}'). Create a new deployment to use another name."] },
                title: "Invalid deployment request", statusCode: 400);
        }

        var (entitlements, refusal) = await LookupEntitlementsAsync(coreApi, identity.UserId, "Your deployment was not changed.", logger, ct);
        if (entitlements is null) return refusal!;

        // The same ceilings as a creation: above them the update is refused and the deployment keeps running as it is.
        if (PlanLimits.Refusal(body.MemoryMb, body.CpuCores, body.DiskMb, entitlements, "Your deployment was not changed.") is { } overPlan) return overPlan;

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

        // The environment: omitted = the deployment keeps the one it has (decided under the row lock when the update begins); given = it replaces it, an empty object clears it.
        // Either way it is proven usable BEFORE anything is recorded: a stored environment that cannot be opened, or a new one that cannot be protected, changes nothing.
        var keepEnvironment = body.EnvVars is null;
        string storedEnvironment;
        try
        {
            if (keepEnvironment)
            {
                protector.Names(deployment.EnvVarsJson);
                storedEnvironment = deployment.EnvVarsJson;   // placeholder: the repository keeps the row's own, read under its lock
            }
            else
            {
                storedEnvironment = protector.Protect(body.EnvVars!);
            }
        }
        catch (EnvironmentProtectionException ex)
        {
            logger.LogError(ex, "The environment of deployment {DeploymentId} could not be protected or read; the update was not begun.", id);
            return EnvironmentUnavailable("Your deployment was not changed.");
        }

        ct.ThrowIfCancellationRequested();   // the last point at which the caller can still say no

        var next = new DeploymentConfig(
            body.ImageRef, body.Port,
            body.MemoryMb, body.CpuCores, body.DiskMb,   // within the plan (checked above)
            body.HealthCheckPath, storedEnvironment, null, BuildVariableMeta.Serialize(body.BuildVariables));

        // From here on the update runs to its end whatever the caller does; only the shutdown of this process interrupts it.
        var outcome = await updater.UpdateAsync(identity.UserId, id, deployment.Name, next, lifetime.ApplicationStopping, keepEnvironment);
        await RecordOutcomeAsync(history, deployment, outcome, "update", DeploymentActors.Owner);
        // A push by a CLI that knows the dashboard's build variables says which ones it built with. Unless they changed since, nothing waits for a build any more.
        if (outcome.Kind == UpdateKind.Updated && body.BuildVariablesRevision is { Length: > 0 } built && built == BuildService.Revision(deployment) && http.RequestServices.GetService<IBuildStore>() is { } builds)
            await builds.MarkVariablesBuiltAsync(id, deployment.BuildEnvJson, CancellationToken.None);

        return await OutcomeResultAsync(outcome, id, deployment, identity.UserId, repo, protector, logger, "update");
    }

    /// <summary>
    /// What an update or a restart (the same machinery, see <see cref="DeploymentUpdater"/>) achieved, as the answer to the caller. <paramref name="verb"/> is "update" or "restart" and only
    /// changes the wording: the statuses, and what is said about the running version, are the same.
    /// </summary>
    internal static async Task<IResult> OutcomeResultAsync(
        UpdateOutcome outcome, string id, Deployment deployment, Guid userId, IDeploymentRepository repo, IEnvironmentProtector protector, ILogger logger, string verb)
    {
        var capitalised = char.ToUpperInvariant(verb[0]) + verb[1..];
        var done = verb.EndsWith('e') ? verb + "d" : verb + "ed";   // "update" -> "updated", "restart" -> "restarted"
        switch (outcome.Kind)
        {
            case UpdateKind.Updated:
                logger.LogInformation("User {UserId} {Verb} deployment {DeploymentId} ({Name}) → {Url}", userId, done, id, deployment.Name, deployment.PublicUrl);
                var updated = await repo.GetAsync(id, CancellationToken.None);   // for the time the update was recorded; the row read before is from before it
                return Results.Ok(WithConfiguration(new DeploymentResponse
                {
                    DeploymentId = id,
                    Name = deployment.Name,
                    PublicUrl = deployment.PublicUrl,
                    Status = "starting",
                    CreatedAt = deployment.CreatedAt,
                    UpdatedAt = updated?.UpdatedAt,
                }, updated ?? deployment, protector, logger));

            case UpdateKind.Refused:
                return outcome.Begin switch
                {
                    UpdateBeginOutcome.NotFound => Results.NotFound(),
                    UpdateBeginOutcome.NotActive => Results.Problem("This deployment has been deleted or is being deleted.", statusCode: 409, title: "Deployment deleted"),
                    UpdateBeginOutcome.StillCreating => Results.Problem("This deployment is still being created. Try again in a moment.", statusCode: 409, title: "Deployment still starting"),
                    UpdateBeginOutcome.Stopped => Results.Problem($"This deployment is stopped. Start it first; then it can be {done}. Your deployment was not changed.", statusCode: 409, title: "Deployment stopped"),
                    _ => Results.Problem("Another update or restart of this deployment is still in progress. Check its status and try again.", statusCode: 409, title: "Update in progress"),
                };

            case UpdateKind.Deleted:
                return Results.Problem($"The deployment was deleted while it was being {done}.", statusCode: 409, title: "Deployment deleted");

            case UpdateKind.Unresolved:
                logger.LogError(outcome.Failure, "The {Verb} of deployment {DeploymentId} for user {UserId} could not be resolved yet.", verb, id, userId);
                return Results.Problem($"The {verb} did not finish. The previous version is being restored automatically; check the deployment's status.", statusCode: 500, title: "Update did not finish");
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
            System.Net.HttpStatusCode.UnprocessableEntity => (422, $"{capitalised} refused", ex.Detail ?? "The image is not acceptable."),
            System.Net.HttpStatusCode.BadGateway => (502, "Image pull failed", "The image could not be pulled from the registry. Check that it exists in your namespace and the digest is correct."),
            System.Net.HttpStatusCode.ServiceUnavailable => (503, "Runtime unavailable", $"The deployment runtime cannot take this {verb} right now. Please try again later."),
            System.Net.HttpStatusCode.Conflict => (409, "Deployment busy", "The deployment is being changed by something else. Please try again."),
            System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed => (409, "Deployment not running", $"The runtime does not hold this deployment right now, so it cannot be {done}."),
            _ when outcome.Failure is EnvironmentProtectionException => (500, "Environment unavailable", "The environment variables could not be opened, so nothing was sent to the runtime."),
            _ => (500, $"{capitalised} failed", $"The {verb} failed. Please try again."),
        };
        return Results.Problem($"{detail} {restored}", statusCode: status, title: title);
    }

    /// <summary>
    /// Restarts a deployment: its container is replaced with a new one built from the SAME configuration (image, limits, environment). The same machinery as an update
    /// (<see cref="DeploymentUpdater"/>): the same lock on the row, the same refusals (still being created, already being updated or restarted, deleted), the same rollback to the previous
    /// container when the new one cannot start, the same recovery after a crash of this service, and the same answer. Also restarts a stopped or crash-looping deployment, which is how the
    /// user starts it again. The status says "updating" while it runs, and <c>updatedAt</c> moves when it succeeds.
    /// </summary>
    private static async Task<IResult> RestartDeploymentAsync(
        string id,
        HttpContext http,
        CoreApiClient coreApi,
        IRuntimeClient runtime,
        IDeploymentRepository repo,
        DeploymentUpdater updater,
        IEnvironmentProtector protector,
        IHostApplicationLifetime lifetime,
        DeploymentHistory history,
        ILogger<CreateDeploymentRequest> logger,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();
        if (!identity.EmailVerified)
        {
            return Results.Json(new ProblemDetails { Title = "Email not verified", Detail = "Please verify your email address before restarting a deployment.", Status = 403 }, statusCode: 403);
        }

        // Somebody else's deployment is indistinguishable from none.
        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId)
            return Results.NotFound();

        // The same access rule as an update: a restart replaces the container, so it is a change like any other.
        var (entitlements, refusal) = await LookupEntitlementsAsync(coreApi, identity.UserId, "Your deployment was not changed.", logger, ct);
        if (entitlements is null) return refusal!;

        // A restart runs the SAVED configuration again: it must fit the plan the owner has now (a downgrade since it was saved). Refused before anything is recorded; nothing is reduced.
        if (PlanLimits.SavedRefusal(deployment, entitlements, "restarted") is { } overPlan) return overPlan;

        if (!await runtime.IsAvailableAsync(ct))
        {
            return Results.Json(new ProblemDetails
            {
                Title = "Runtime Manager unavailable",
                Detail = "The deployment runtime is temporarily unavailable. Please try again. Your deployment was not changed.",
                Status = 503,
            }, statusCode: 503);
        }

        // The stored environment must be openable BEFORE anything is recorded; otherwise the old container would be removed for a new one that cannot get its variables.
        try { protector.Names(deployment.EnvVarsJson); }
        catch (EnvironmentProtectionException ex)
        {
            logger.LogError(ex, "The environment of deployment {DeploymentId} cannot be read; the restart was not begun.", id);
            return EnvironmentUnavailable("Your deployment was not changed.");
        }

        ct.ThrowIfCancellationRequested();   // the last point at which the caller can still say no

        // next = null: keep the whole configuration, as it is under the row lock when the restart begins.
        var outcome = await updater.UpdateAsync(identity.UserId, id, deployment.Name, next: null, lifetime.ApplicationStopping);
        await RecordOutcomeAsync(history, deployment, outcome, "restart", DeploymentActors.Owner);
        return await OutcomeResultAsync(outcome, id, deployment, identity.UserId, repo, protector, logger, "restart");
    }

    private static async Task<IResult> ListDeploymentsAsync(
        HttpContext http,
        IDeploymentRepository repo,
        IRuntimeClient runtime,
        IEnvironmentProtector protector,
        ILogger<CreateDeploymentRequest> logger,
        CancellationToken ct)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();

        var deployments = await repo.GetForUserAsync(identity.UserId, ct);

        var responses = new List<DeploymentResponse>(deployments.Count);
        foreach (var d in deployments)
        {
            // Fetch live status from Runtime; fall back to persisted status if unavailable. A stopped deployment (or one being stopped or started) is what its row says.
            string? live = null;
            if (d.StopRequestedAt is null && d.UpdateStartedAt is null)
            {
                try
                {
                    var runtimeStatus = await runtime.GetStatusAsync(d.DeploymentId, ct);
                    if (runtimeStatus is not null)
                        live = runtimeStatus.Status.ToString().ToLowerInvariant();
                }
                catch { /* use persisted status */ }
            }

            // While an update runs, what the Runtime Manager reports (a container being replaced) is not the deployment's status (DisplayState says "updating").
            responses.Add(ResponseFor(d, Lifecycle.DisplayState(d, live), protector, logger));
        }

        return Results.Ok(responses);
    }

    private static async Task<IResult> GetDeploymentAsync(
        string id,
        HttpContext http,
        IDeploymentRepository repo,
        IRuntimeClient runtime,
        IEnvironmentProtector protector,
        ILogger<CreateDeploymentRequest> logger,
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
        if (deployment.StoppedAt is null && deployment.StopRequestedAt is null)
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
        if (deployment.StopRequestedAt is not null && deployment.StoppedAt is null) status = Lifecycle.DisplayState(deployment);

        return Results.Ok(ResponseFor(deployment, status, protector, logger) with { RestartCount = restartCount, LastError = lastError });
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
        IDomainRepository domains,
        DeletionConfirmer confirmer,
        DeploymentHistory history,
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
        // Its custom domains are released with it (the Runtime forgets them too), each recorded in the history.
        foreach (var released in await domains.RemoveForDeploymentAsync(id, "deployment deleted", DateTimeOffset.UtcNow, ct))
            await history.RecordAsync(deployment, DeploymentEventTypes.DomainRemoved, DeploymentActors.Owner, $"Custom domain {released.Hostname} released: the deployment was deleted.");
        if (deployment.StoppedAt is null) await history.RecordAsync(deployment, DeploymentEventTypes.DeleteRequested, DeploymentActors.Owner);

        if (await confirmer.TryConfirmAsync(id, ct))
        {
            await history.RecordAsync(deployment, DeploymentEventTypes.Deleted, DeploymentActors.Owner);
            logger.LogInformation("User {UserId} deleted deployment {DeploymentId}", identity.UserId, id);
            return Results.NoContent();
        }

        logger.LogWarning("Deletion of {DeploymentId} recorded for user {UserId}; the Runtime Manager has not confirmed it yet and it will be retried.", id, identity.UserId);
        return Results.Json(new { deploymentId = id, status = DeploymentRepository.StatusDeleting }, statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>The header only the Gateway's operator endpoint sets (the user proxy forwards an allowlist that does not contain it). Its value names the action.</summary>
    public const string OperatorHeader = "X-Awid-Operator";

    /// <summary>
    /// The operator takes a deployment down, whoever owns it: <c>DELETE /api/operator/deployments/{idOrName}</c> (the Gateway's operator endpoint, authenticated there, is the only caller).
    /// <c>idOrName</c> is a deployment id or the name of an ACTIVE deployment (ambiguous or unknown names are refused, never guessed). It is the user's own delete with the same durable
    /// mechanism: the intent is recorded FIRST (the row stops being wanted, so no recovery, reconciliation or update can bring it back), then the Runtime Manager is asked to stop and remove
    /// the container, route and network. 200 <c>removed</c> is answered only when the Runtime Manager confirmed it AND no longer reports the deployment; 202 <c>deleting</c> when the
    /// confirmation has not come yet (the retry loop carries on, and a repeated call asks again); 502 <c>still_present</c> when it confirmed but still reports the deployment (the orphan sweep removes it).
    /// </summary>
    private static async Task<IResult> OperatorTakedownAsync(
        string idOrName,
        HttpContext http,
        IDeploymentRepository repo,
        IDomainRepository domains,
        DeletionConfirmer confirmer,
        IRuntimeClient runtime,
        TimeProvider time,
        DeploymentHistory history,
        ILogger<DeploymentRepository> logger,
        CancellationToken ct)
    {
        if (!string.Equals(http.Request.Headers[OperatorHeader].ToString(), "takedown", StringComparison.Ordinal))
        {
            return Results.Json(new ProblemDetails { Title = "Forbidden", Detail = "This is the operator's endpoint.", Status = 403 }, statusCode: 403);
        }

        if (idOrName.Length is < 1 or > 64 || !idOrName.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return Results.Problem("Give a deployment id or a deployment name (lower-case letters, digits and '-').", statusCode: 400, title: "Invalid deployment");

        // An id first (it can name a deployment that is already being deleted: a repeated takedown asks the Runtime Manager again); otherwise the name of an ACTIVE deployment.
        var target = await repo.GetAsync(idOrName, ct);
        if (target is null)
        {
            var byName = await repo.GetActiveByNameAsync(idOrName, ct);
            if (byName.Count > 1)
            {
                return Results.Json(new { title = "Ambiguous name", status = 409, detail = $"{byName.Count} active deployments are named '{idOrName}'. Use a deployment id.", deploymentIds = byName.Select(d => d.DeploymentId) }, statusCode: 409);
            }

            target = byName.SingleOrDefault();
        }

        if (target is null) return Results.NotFound();

        var id = target.DeploymentId;
        await repo.RequestDeletionAsync(id, time.GetUtcNow(), DeploymentRepository.StatusDeleting, "Taken down by the operator.", ct);
        foreach (var released in await domains.RemoveForDeploymentAsync(id, "deployment taken down", time.GetUtcNow(), ct))
            await history.RecordAsync(target, DeploymentEventTypes.DomainRemoved, DeploymentActors.Admin, $"Custom domain {released.Hostname} released: the deployment was taken down by the platform operator.");
        if (target.StoppedAt is null) await history.RecordAsync(target, DeploymentEventTypes.TakenDown, DeploymentActors.Admin, "The deployment was taken down by the platform operator.");

        string status;
        if (!await confirmer.TryConfirmAsync(id, ct))
        {
            status = "deleting";
        }
        else
        {
            // "Confirmed" is the Runtime Manager's own answer to the delete; look once more at what it holds, because the point of a takedown is that the container is really gone.
            bool? present;
            try { present = await runtime.GetStatusAsync(id, ct) is not null; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Operator takedown of {DeploymentId}: could not check afterwards what the Runtime Manager holds.", id);
                present = null;   // not verified: said so (202), never "removed"
            }

            status = present switch { false => "removed", true => "still_present", null => "deleting" };
        }

        logger.LogWarning("Operator took down deployment {DeploymentId} ({Name}, user {UserId}): {Status}.", id, target.Name, target.UserId, status);
        var body = new { deploymentId = id, name = target.Name, userId = target.UserId, status };
        return status switch
        {
            "removed" => Results.Ok(body),
            "deleting" => Results.Json(body, statusCode: StatusCodes.Status202Accepted),
            _ => Results.Json(body, statusCode: StatusCodes.Status502BadGateway),
        };
    }

    /// <summary>The response for a row (configuration included, never an environment value) with the status a person is shown.</summary>
    internal static DeploymentResponse ResponseFor(Deployment d, string status, IEnvironmentProtector protector, ILogger logger) => WithConfiguration(new DeploymentResponse
    {
        DeploymentId = d.DeploymentId,
        Name = d.Name,
        PublicUrl = d.PublicUrl,
        Subdomain = d.CurrentSubdomain,
        Status = status,
        CreatedAt = d.CreatedAt,
        UpdatedAt = d.UpdatedAt,
        LastError = d.StopRequestedAt is not null ? d.LastError : null,
        StoppedSince = d.StoppedAt is null ? d.StopRequestedAt : null,
        StoppedBy = d.StoppedAt is null && d.StopRequestedAt is not null ? d.StoppedBy : null,
    }, d, protector, logger);

    /// <summary>The history entry for what an update, a restart or an environment change achieved. Refusals changed nothing and are not history.</summary>
    internal static Task RecordOutcomeAsync(DeploymentHistory history, Deployment deployment, UpdateOutcome outcome, string verb, string actor)
    {
        var restart = verb == "restart";
        var environment = verb == "environment";
        var failure = outcome.Failure is RuntimeException { Detail: { Length: > 0 } detail } ? detail : null;
        return outcome.Kind switch
        {
            UpdateKind.Updated => history.RecordAsync(deployment, restart ? DeploymentEventTypes.Restarted : environment ? DeploymentEventTypes.EnvironmentChanged : DeploymentEventTypes.Updated, actor),
            UpdateKind.RolledBack => history.RecordAsync(deployment, DeploymentEventTypes.RolledBack, actor,
                $"The {(restart ? "restart" : environment ? "environment change" : "update")} failed{(failure is null ? "" : $" ({failure})")}; the previous version was restored."),
            UpdateKind.NothingChanged or UpdateKind.NotRestored or UpdateKind.Unresolved => history.RecordAsync(deployment, restart ? DeploymentEventTypes.RestartFailed : DeploymentEventTypes.UpdateFailed, actor,
                outcome.Kind == UpdateKind.NothingChanged ? $"Refused by the runtime{(failure is null ? "" : $": {failure}")}; nothing was changed."
                : "The previous version could not be restored yet; it is being retried automatically."),
            _ => Task.CompletedTask,
        };
    }

    /// <summary>The identity the Gateway vouches for, for the other endpoint classes of this service.</summary>
    internal static RequestIdentity? IdentityOf(HttpContext http) => ExtractIdentity(http);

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

    internal sealed record RequestIdentity(Guid UserId, string Email, bool EmailVerified);

    /// <summary>
    /// Where this user's images go: the registry host and the user's own namespace (their user id), which <c>awid deploy init</c> writes into <c>awid.toml</c>. The same two values the dashboard already
    /// shows; nothing here grants access to the registry (that stays the registry's own authentication).
    /// </summary>
    private static IResult GetRegistryAsync(HttpContext http, IOptions<DeployOptions> options)
    {
        var identity = ExtractIdentity(http);
        if (identity is null) return Results.Unauthorized();
        var host = new RegistryAlias(options).ToPublic(options.Value.AcrHostname);
        if (string.IsNullOrWhiteSpace(host)) return Results.NotFound();
        return Results.Ok(new { registry = host, userId = identity.UserId.ToString("D"), imagePrefix = $"{host}/{identity.UserId:D}" });
    }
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

    /// <summary>
    /// The environment variables. OMITTED (or null): on a creation there are none; on an update the deployment KEEPS the environment it has. An object REPLACES it, and an empty object
    /// ({}) clears it. The distinction is the point of the property being nullable: do not give it a default.
    /// </summary>
    public IReadOnlyDictionary<string, string>? EnvVars { get; init; }

    /// <summary>
    /// The NAMES (never values) of the build-time variables of the image being deployed, as the CLI reports them with a push. Omitted on an update: what is recorded stays. They are informational
    /// (the dashboard shows them apart from the runtime environment): the platform never receives, stores or uses a build-time value.
    /// </summary>
    public BuildVariablesDto? BuildVariables { get; init; }

    /// <summary>The <c>revision</c> of the dashboard's build variables that this image was built with (the CLI read them for this push).</summary>
    public string? BuildVariablesRevision { get; init; }
}

public sealed record DeploymentResponse
{
    public required string DeploymentId { get; init; }
    public required string Name { get; init; }
    public required string PublicUrl { get; init; }

    /// <summary>The subdomain it is served at (the first label of <see cref="PublicUrl"/>); its name until its owner changed it.</summary>
    public string? Subdomain { get; init; }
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

    /// <summary>The names of the build-time variables the last CLI push reported; null when it reported none (an older CLI).</summary>
    public BuildVariablesDto? BuildVariables { get; init; }

    /// <summary>When the deployment was stopped (it still exists: Start runs it again); null while it is meant to run.</summary>
    public DateTimeOffset? StoppedSince { get; init; }

    /// <summary>Who stopped it: <c>owner</c> or <c>admin</c> (an owner cannot start what an administrator stopped).</summary>
    public string? StoppedBy { get; init; }
}
