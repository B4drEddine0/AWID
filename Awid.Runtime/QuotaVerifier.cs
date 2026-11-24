using System.Text.RegularExpressions;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Options;

namespace Awid.Runtime;

/// <summary>
/// Verifies that XFS pquota disk enforcement is active before the Runtime Manager accepts any container lifecycle requests. Creates a
/// test container, attempts to write beyond the quota, and confirms the write fails. Refuses to start if quotas are non-functional.
///
/// The test image is <see cref="RuntimeOptions.QuotaTestImage"/>: a digest-pinned official BusyBox image that the operator has pulled onto the VM
/// beforehand (docs/deploy-vm-setup.md). It is never pulled by the Runtime Manager and never referenced by a tag, so what runs here is exactly what
/// the operator vetted. A missing image, an unpinned reference or a test that does not finish within <see cref="RuntimeOptions.QuotaTestTimeout"/>
/// is a failed check.
/// </summary>
public sealed partial class QuotaVerifier(IDockerClient docker, IOptions<RuntimeOptions> options, ILogger<QuotaVerifier> logger)
{
    private const string TestContainerPrefix = "awid-quota-test-";

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._:/-]*@sha256:[0-9a-f]{64}\z")]
    private static partial Regex PinnedImagePattern();

    /// <summary>Why the configured quota test image is unusable (empty, a tag, or not digest-pinned), or null.</summary>
    public static string? ImageProblem(string? image) =>
        string.IsNullOrWhiteSpace(image) ? "Runtime:QuotaTestImage is not configured (a digest-pinned BusyBox image, pre-pulled by the operator)."
        : !PinnedImagePattern().IsMatch(image) ? "Runtime:QuotaTestImage must be pinned by digest (name@sha256:<64 hex digits>); a tag such as :latest is not accepted."
        : null;

    public async Task<bool> VerifyAsync(CancellationToken ct)
    {
        var opts = options.Value;
        if (ImageProblem(opts.QuotaTestImage) is { } problem)
        {
            logger.LogError("{Problem}", problem);
            return false;
        }

        logger.LogInformation("Verifying XFS pquota disk enforcement with {Image}...", opts.QuotaTestImage);

        // The image must already be on the host: this check never pulls.
        try { await docker.Images.InspectImageAsync(opts.QuotaTestImage, ct); }
        catch (DockerImageNotFoundException)
        {
            logger.LogError("The quota test image {Image} is not present on this host. Pull it once, by digest, as the operator (docs/deploy-vm-setup.md); the Runtime Manager never pulls it.", opts.QuotaTestImage);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The quota test image could not be inspected");
            return false;
        }

        var containerName = $"{TestContainerPrefix}{Guid.NewGuid():N}";

        try
        {
            // Create a container with a 1 MB disk quota
            var createResponse = await docker.Containers.CreateContainerAsync(new CreateContainerParameters
            {
                Name = containerName,
                Image = opts.QuotaTestImage,
                // Write 2 MB of zeros — should fail because quota is 1 MB
                Cmd = ["sh", "-c", "dd if=/dev/zero of=/tmp/testfile bs=1M count=2 2>&1; echo EXIT:$?"],
                HostConfig = new HostConfig
                {
                    StorageOpt = new Dictionary<string, string>
                    {
                        ["size"] = "1m",
                    },
                    AutoRemove = false,
                    NetworkMode = "none",
                },
            }, ct);

            var containerId = createResponse.ID;

            try
            {
                await docker.Containers.StartContainerAsync(containerId, new ContainerStartParameters(), ct);

                // Wait for the container to finish, but never for ever.
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(opts.QuotaTestTimeout);
                try { await docker.Containers.WaitContainerAsync(containerId, waitCts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    logger.LogError("The quota test container did not finish within {Timeout}; the check fails.", opts.QuotaTestTimeout);
                    return false;
                }

                // Collect logs to inspect output (useTty:false = properly demultiplexed stdout/stderr)
                using var multiplexed = await docker.Containers.GetContainerLogsAsync(containerId, false, new ContainerLogsParameters
                {
                    ShowStdout = true,
                    ShowStderr = true,
                }, ct);

                var (stdout, stderr) = await multiplexed.ReadOutputToEndAsync(ct);
                var logs = stdout + stderr;

                // If quotas are enforced, dd will fail with a "No space left on device" error
                // The exit code from dd will be non-zero
                if (logs.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
                    || logs.Contains("EXIT:1", StringComparison.Ordinal))
                {
                    logger.LogInformation("XFS pquota disk enforcement verified — write beyond quota was blocked.");
                    return true;
                }

                // If dd succeeded (wrote 2 MB into a 1 MB quota), quotas are not enforced
                logger.LogError(
                    "XFS pquota verification FAILED — a 2 MB write into a 1 MB quota container succeeded. " +
                    "Ensure Docker is using the overlay2 storage driver with XFS pquota mounted. Container logs: {Logs}",
                    logs);
                return false;
            }
            finally
            {
                await CleanupContainerAsync(containerId);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "XFS pquota verification failed with an unexpected error");
            return false;
        }
    }

    private async Task CleanupContainerAsync(string containerId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await docker.Containers.RemoveContainerAsync(containerId, new ContainerRemoveParameters
            {
                Force = true,
                RemoveVolumes = true,
            }, cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove quota test container {ContainerId}", containerId);
        }
    }
}
