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
            catch (InvalidStartRequestException ex)
            {
                return Results.BadRequest(new { error = "Invalid start request", problems = ex.Problems });
            }
            catch (Exception ex) when (ex is DeploymentExistsException or DeploymentStoppingException or DeploymentDeletedException)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (FirewallNotVerifiedException ex)
            {
                logger.LogError(ex, "Refusing to start deployment {DeploymentId}: firewall not verified", request.DeploymentId);
                return Results.Problem(ex.Message, statusCode: 503);
            }
            catch (CapacityException ex)
            {
                logger.LogWarning("Refusing to start deployment {DeploymentId}: {Reason}", request.DeploymentId, ex.Message);
                return Results.Problem(ex.Message, statusCode: 503);
            }
            catch (ImageStorageException ex)
            {
                logger.LogWarning("Refusing to start deployment {DeploymentId}: {Reason}", request.DeploymentId, ex.Message);
                return Results.Problem(ex.Message, statusCode: 503);
            }
            catch (ImagePolicyException ex)
            {
                logger.LogWarning("Refusing to start deployment {DeploymentId}: {Reason}", request.DeploymentId, ex.Message);
                return Results.Problem(ex.Message, statusCode: 422);
            }
            catch (ImagePullException ex)
            {
                logger.LogWarning("Image pull failed for deployment {DeploymentId}: {Reason}", request.DeploymentId, ex.Message);
                return Results.Problem(ex.Message, statusCode: 502);
            }
            catch (RegistryCredentialException ex)
            {
                logger.LogError("Registry credential problem starting deployment {DeploymentId}: {Reason}", request.DeploymentId, ex.Message);
                return Results.Problem("The registry credential of the Runtime Manager is unusable; see its log.", statusCode: 503);
            }
            catch (AppliedConfigurationException ex)
            {
                logger.LogError(ex, "Docker did not apply the requested configuration for deployment {DeploymentId}", request.DeploymentId);
                return Results.Problem(ex.Message, statusCode: 500);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Not the caller's cancellation: a delete of this deployment cancelled the start. Nothing is left behind.
                return Results.Conflict(new { error = "The start was cancelled by a delete of the same deployment." });
            }
            catch (Exception ex) when (ex is BridgeNameCollisionException or NetworkConfigurationException or CaddyClient.HostnameInUseException)
            {
                logger.LogError(ex, "Network conflict starting deployment {DeploymentId}", request.DeploymentId);
                return Results.Problem(ex.Message, statusCode: 409);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to start deployment {DeploymentId}", request.DeploymentId);
                return Results.Problem(ex.Message, statusCode: 500);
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
                PublicUrl = $"https://{state.StartRequest.DeploymentName}.{options.Value.PublicDomain}",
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
