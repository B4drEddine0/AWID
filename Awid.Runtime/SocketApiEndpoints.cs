using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>The HTTP endpoints of the Runtime Manager API. Thin: validation and mapping of failures to status codes; the work is in <see cref="DeploymentService"/>.</summary>
public static class SocketApiEndpoints
{
    public static void Map(
        IEndpointRouteBuilder app,
        DeploymentService deployments,
        ContainerManager containers,
        DeploymentRegistry registry,
        DeploymentInventory inventory,
        RuntimeDiagnostics diagnostics,
        IFirewallGate gate,
        IOptions<RuntimeOptions> options,
        ILogger logger)
    {
        // The status a start or a replacement failure is reported with. One place, so a start and a replacement can never answer the same failure differently.
        IResult MapStartFailure(Exception failure, string deploymentId, CancellationToken ct)
        {
            switch (failure)
            {
                case InvalidStartRequestException ex:
                    return Results.BadRequest(new { error = "Invalid start request", problems = ex.Problems });
                case DeploymentNotFoundException ex:
                    return Results.NotFound(new { error = ex.Message });
                case DeploymentExistsException or DeploymentStoppingException or DeploymentDeletedException or DeploymentNotReplaceableException:
                    return Results.Conflict(new { error = failure.Message });
                case FirewallNotVerifiedException ex:
                    logger.LogError(ex, "Refusing to start deployment {DeploymentId}: firewall not verified", deploymentId);
                    return Results.Problem(ex.Message, statusCode: 503);
                case CapacityException ex:
                    logger.LogWarning("Refusing to start deployment {DeploymentId}: {Reason}", deploymentId, ex.Message);
                    return Results.Problem(ex.Message, statusCode: 503);
                case ImageStorageException ex:
                    logger.LogWarning("Refusing to start deployment {DeploymentId}: {Reason}", deploymentId, ex.Message);
                    return Results.Problem(ex.Message, statusCode: 503);
                case ReplacementUnhealthyException ex:
                    // Only a replacement raises it, and then always with X-Awid-Rolled-Back (the previous version is restored, or its restoration is retried).
                    logger.LogWarning("The new version of deployment {DeploymentId} did not become healthy: {Reason}", deploymentId, ex.Message);
                    return Results.Problem(ex.Message, statusCode: 422);
                case ImagePolicyException ex:
                    logger.LogWarning("Refusing to start deployment {DeploymentId}: {Reason}", deploymentId, ex.Message);
                    return Results.Problem(ex.Message, statusCode: 422);
                case ImagePullException ex:
                    logger.LogWarning("Image pull failed for deployment {DeploymentId}: {Reason}", deploymentId, ex.Message);
                    return Results.Problem(ex.Message, statusCode: 502);
                case RegistryCredentialException ex:
                    logger.LogError("Registry credential problem starting deployment {DeploymentId}: {Reason}", deploymentId, ex.Message);
                    return Results.Problem("The registry credential of the Runtime Manager is unusable; see its log.", statusCode: 503);
                case AppliedConfigurationException ex:
                    logger.LogError(ex, "Docker did not apply the requested configuration for deployment {DeploymentId}", deploymentId);
                    return Results.Problem(ex.Message, statusCode: 500);
                case OperationCanceledException when !ct.IsCancellationRequested:
                    // Not the caller's cancellation: a delete of this deployment cancelled the start. Nothing is left behind.
                    return Results.Conflict(new { error = "The start was cancelled by a delete of the same deployment." });
                case BridgeNameCollisionException or NetworkConfigurationException or CaddyClient.HostnameInUseException:
                    logger.LogError(failure, "Network conflict starting deployment {DeploymentId}", deploymentId);
                    return Results.Problem(failure.Message, statusCode: 409);
                default:
                    logger.LogError(failure, "Failed to start deployment {DeploymentId}", deploymentId);
                    return Results.Problem(failure.Message, statusCode: 500);
            }
        }

        // POST /deployments  — start a container
        app.MapPost("/deployments", async (StartRequest request, CancellationToken ct) =>
        {
            // Validate everything that reaches a Docker name, a kernel interface name, a hostname, an upstream address or a resource limit.
            var problems = RequestValidator.Validate(request, options.Value);
            if (problems.Count > 0)
                return Results.BadRequest(new { error = "Invalid start request", problems });

            try
            {
                var response = await deployments.StartAsync(request, ct);
                return Results.Created($"/deployments/{request.DeploymentId}", response);
            }
            catch (Exception ex)
            {
                return MapStartFailure(ex, request.DeploymentId, ct);
            }
        });

        // PUT /deployments/{id}  — replace the container of a deployment this Runtime Manager holds (same ID, hostname, route and network). 200 with the start response.
        // A failure after the replacement changed something carries X-Awid-Rolled-Back: true when the previous container runs again, false when it could not be restored
        // (the deployment is then recorded as Failed and the health checker keeps trying to start the previous configuration). A refusal before anything changed (400, 404, 409, 503)
        // carries no header; the Deploy API reads any other failure without the header as "unknown", not as "nothing changed".
        app.MapPut("/deployments/{id}", async (string id, StartRequest request, CancellationToken ct) =>
        {
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid deployment ID" });
            if (!string.Equals(id, request.DeploymentId, StringComparison.Ordinal))
                return Results.BadRequest(new { error = "Invalid start request", problems = new[] { "The deployment ID in the body is not the one in the path." } });
            var problems = RequestValidator.Validate(request, options.Value);
            if (problems.Count > 0)
                return Results.BadRequest(new { error = "Invalid start request", problems });

            try
            {
                return Results.Ok(await deployments.ReplaceAsync(request, ct));
            }
            catch (ReplaceFailedException ex)
            {
                logger.LogError(ex, "Replacement of deployment {DeploymentId} failed ({Outcome})", id, ex.RolledBack ? "the previous container runs again" : "the previous container could not be restored: " + ex.RestoreProblem);
                return new RollbackHeaderResult(MapStartFailure(ex.InnerException ?? ex, id, ct), ex.RolledBack);
            }
            catch (Exception ex)
            {
                return MapStartFailure(ex, id, ct);
            }
        });

        // GET /diagnostics  — counts, reserved capacity, the firewall verdict and the last reconciliation: for an operator or an alert. No configuration, no secrets.
        app.MapGet("/diagnostics", async (CancellationToken ct) =>
        {
            try { return Results.Ok(await diagnostics.BuildAsync(ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Building the diagnostics failed");
                return Results.Problem("Diagnostics are unavailable (Docker could not be read).", statusCode: 503);
            }
        });

        // GET /deployments  — the IDs of everything this Runtime Manager holds (containers, networks, routes, registry). Names only; see DeploymentInventory.
        app.MapGet("/deployments", async (CancellationToken ct) =>
        {
            try { return Results.Ok(new DeploymentInventoryResponse { DeploymentIds = await inventory.ListAsync(ct) }); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Docker could not be read: "I could not look" must not look like "nothing there".
                logger.LogError(ex, "Listing deployments failed");
                return Results.Problem("The deployments could not be listed.", statusCode: 503);
            }
        });

        // GET /deployments/{id}  — get status
        app.MapGet("/deployments/{id}", async (string id, CancellationToken ct) =>
        {
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid deployment ID" });

            var state = registry.Get(id);
            if (state is null)
            {
                // A delete whose teardown has not finished is reported as Stopping even if the registry entry is gone.
                if (registry.IsStopping(id))
                    return Results.Ok(new ContainerStatusResponse
                    {
                        DeploymentId = id, DeploymentName = id, Status = DeploymentStatus.Stopping, ContainerId = null, PublicUrl = null,
                        StartedAt = null, RestartCount = 0, LastError = "Delete in progress or interrupted; retry the delete.",
                    });

                // Check Docker directly in case the registry was cleared
                var (running, restarts, lastError) = await containers.GetStatusAsync(id, ct);
                if (!running && restarts == 0 && lastError == "Container not found")
                    return Results.NotFound();

                return Results.Ok(new ContainerStatusResponse
                {
                    DeploymentId = id,
                    DeploymentName = id,
                    Status = running ? DeploymentStatus.Running : DeploymentStatus.Stopped,
                    ContainerId = null,
                    PublicUrl = null,
                    StartedAt = null,
                    RestartCount = restarts,
                    LastError = lastError,
                });
            }

            return Results.Ok(new ContainerStatusResponse
            {
                DeploymentId = state.DeploymentId,
                DeploymentName = state.StartRequest.DeploymentName,
                Status = state.Status,
                ContainerId = string.IsNullOrEmpty(state.ContainerId) ? null : state.ContainerId,   // a start still in flight has no container yet
                PublicUrl = deployments.PublicUrlOf(state),
                StartedAt = state.StartedAt,
                RestartCount = state.RestartCount,
                LastError = state.LastError,
            });
        });

        // DELETE /deployments/{id}  — stop and remove. Idempotent: a failed delete leaves the deployment Stopping and a retry finishes it.
        app.MapDelete("/deployments/{id}", async (string id, CancellationToken ct) =>
        {
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid deployment ID" });

            try
            {
                await deployments.StopAsync(id, ct);
                return Results.NoContent();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to stop deployment {DeploymentId}; it stays Stopping and will not be restarted", id);
                return Results.Problem(ex.Message, statusCode: 500);
            }
        });

        // POST /deployments/{id}/stop  — stop WITHOUT deleting (see DeploymentService.SuspendAsync). 204 also when nothing was held (already stopped). 409: a delete or a start is
        // under way. Never the DELETE above: a stopped deployment can be started again at once with POST /deployments.
        app.MapPost("/deployments/{id}/stop", async (string id, CancellationToken ct) =>
        {
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid deployment ID" });

            try
            {
                await deployments.SuspendAsync(id, ct);
                return Results.NoContent();
            }
            catch (Exception ex) when (ex is DeploymentStoppingException or DeploymentNotReplaceableException)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Failed to stop deployment {DeploymentId}; a retry finishes it", id);
                return Results.Problem("The deployment could not be stopped completely; retry the stop.", statusCode: 500);
            }
        });

        // PUT /deployments/{id}/hostnames  {"hostnames": ["app.example.com"]}  — the deployment's verified custom host names (the Deploy API's whole, current list; idempotent).
        // 200 {"applied": true} when the running deployment's route was rewritten, {"applied": false} when it does not run here (applied at its next start). 400: a name
        // that is not an acceptable custom host name (never under the public domain). 409: a name is served by another deployment's route, or a delete is under way.
        app.MapPut("/deployments/{id}/hostnames", async (string id, HostnamesRequest request, CancellationToken ct) =>
        {
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid deployment ID" });
            try
            {
                var applied = await deployments.SetCustomHostnamesAsync(id, request.Hostnames ?? [], ct);
                return Results.Ok(new { applied });
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (CaddyClient.HostnameInUseException ex) { return Results.Problem(ex.Message, statusCode: 409); }
            catch (DeploymentStoppingException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (FirewallNotVerifiedException ex) { return Results.Problem(ex.Message, statusCode: 503); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Setting the custom host names of {DeploymentId} failed", id);
                return Results.Problem("The custom host names could not be applied; retry.", statusCode: 500);
            }
        });

        // PUT /deployments/{id}/subdomains  {"subdomains": ["new", "old"]}  — where the deployment is served under the public domain, the current subdomain first. The route is
        // rewritten in place; the container is not touched. Same answers as the custom host names above.
        app.MapPut("/deployments/{id}/subdomains", async (string id, SubdomainsRequest request, CancellationToken ct) =>
        {
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid deployment ID" });
            try
            {
                var applied = await deployments.SetSubdomainsAsync(id, request.Subdomains ?? [], ct);
                return Results.Ok(new { applied });
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (CaddyClient.HostnameInUseException ex) { return Results.Problem(ex.Message, statusCode: 409); }
            catch (Exception ex) when (ex is DeploymentStoppingException or DeploymentNotReplaceableException) { return Results.Conflict(new { error = ex.Message }); }
            catch (FirewallNotVerifiedException ex) { return Results.Problem(ex.Message, statusCode: 503); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Setting the subdomains of {DeploymentId} failed", id);
                return Results.Problem("The subdomain could not be applied; retry.", statusCode: 500);
            }
        });

        // GET /certificates/{hostname}  — whether Caddy serves a trusted certificate for a custom host name (see CertificateProbe). Only for a name a deployment carries:
        // this is not a general TLS probe.
        app.MapGet("/certificates/{hostname}", async (string hostname, CancellationToken ct) =>
        {
            if (!deployments.ServesCustomHostname(hostname)) return Results.NotFound(new { error = "No deployment carries this custom host name." });
            var result = await CertificateProbe.ProbeAsync(hostname, options.Value.CaddyHttpsEndpoint, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(10), ct);
            return Results.Ok(result);
        });

        // GET /deployments/{id}/logs?tail=100  — recent container logs
        app.MapGet("/deployments/{id}/logs", async (string id, int? tail, CancellationToken ct) =>
        {
            // The ID is validated before it reaches the docker command line: an unvalidated route value here would let a caller
            // inject extra arguments or flags into "docker logs".
            if (!TenantNaming.IsValidDeploymentId(id)) return Results.BadRequest(new { error = "Invalid deployment ID" });

            var lineCount = Math.Clamp(tail ?? 100, 1, 5000);
            var containerName = ContainerManager.ContainerName(id);

            try
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo("docker")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var argument in new[] { "logs", "--tail", lineCount.ToString(System.Globalization.CultureInfo.InvariantCulture), containerName })
                    startInfo.ArgumentList.Add(argument);

                using var process = new System.Diagnostics.Process { StartInfo = startInfo };

                process.Start();

                // docker logs writes the container output to stdout and its own diagnostics to stderr.
                // Merge both into the response so users see the container's combined output.
                var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
                var stderrTask = process.StandardError.ReadToEndAsync(ct);

                await process.WaitForExitAsync(ct);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;

                if (process.ExitCode != 0 && stdout.Length == 0)
                {
                    // docker exited with an error (container doesn't exist, etc.)
                    if (stderr.Contains("No such container"))
                        return Results.NotFound();

                    return Results.Problem($"docker logs failed: {stderr}", statusCode: 500);
                }

                // Container output goes to stdout; container stderr also goes to docker logs stdout.
                // If stdout is empty but stderr has content, it may be the container wasn't started yet.
                var combined = stdout.Length > 0 ? stdout : stderr;
                return Results.Text(combined, "text/plain");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to retrieve logs for deployment {DeploymentId}", id);
                return Results.Problem(ex.Message, statusCode: 500);
            }
        });

        // GET /health  — 200 only while the firewall verdict is current and good; 503 otherwise (new deployments are refused then).
        app.MapGet("/health", async (CancellationToken ct) =>
        {
            var verdict = await gate.CheckAsync(ct);
            return verdict.Ok
                ? Results.Ok(new { status = "ok", firewall = "verified" })
                : Results.Json(new { status = "degraded", firewall = verdict.Reason }, statusCode: 503);
        });
    }
}

/// <summary>Sets <c>X-Awid-Rolled-Back</c> on the response of a failed replacement, then lets the wrapped result write the rest.</summary>
internal sealed class RollbackHeaderResult(IResult inner, bool rolledBack) : IResult
{
    public const string HeaderName = "X-Awid-Rolled-Back";

    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.Headers[HeaderName] = rolledBack ? "true" : "false";
        return inner.ExecuteAsync(httpContext);
    }
}
