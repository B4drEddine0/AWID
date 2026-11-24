using Awid.Deploy.Data;

namespace Awid.Deploy;

/// <summary>
/// Asks the Runtime Manager to delete a deployment and records the CONFIRMATION. The deletion INTENT is recorded earlier and separately
/// (<see cref="IDeploymentRepository.RequestDeletionAsync"/>); this is the second half: the row leaves the "deleting" state only when the Runtime
/// Manager answered 204 or 404. No answer, a timeout, a socket error or an error status leaves the row "deleting", to be retried by
/// <see cref="DeletionRetryService"/> (and by the user's next DELETE) until the Runtime Manager confirms. The call is idempotent on both sides.
/// </summary>
public sealed class DeletionConfirmer(IDeploymentRepository repo, IRuntimeClient runtime, TimeProvider time, ILogger<DeletionConfirmer> logger)
{
    /// <summary>True when the Runtime Manager confirmed the teardown and the row was marked confirmed.</summary>
    public async Task<bool> TryConfirmAsync(string deploymentId, CancellationToken ct)
    {
        try
        {
            await runtime.StopAsync(deploymentId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not confirmed: the row stays "deleting" and the delete is retried. (RuntimeClient turns every transport failure into RuntimeException;
            // anything else is treated the same way, because "not confirmed" is the only safe reading of an unexpected failure.)
            logger.LogWarning("Runtime Manager did not confirm the deletion of {DeploymentId} ({Reason}); it stays 'deleting' and is retried.", deploymentId, ex.Message);
            return false;
        }

        await repo.MarkDeleteConfirmedAsync(deploymentId, time.GetUtcNow(), ct);
        return true;
    }
}
