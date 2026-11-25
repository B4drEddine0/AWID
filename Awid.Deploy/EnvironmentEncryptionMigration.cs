using Awid.Deploy.Data;
using Microsoft.EntityFrameworkCore;

namespace Awid.Deploy;

/// <summary>
/// Rewrites environments stored in the LEGACY clear-text form (see <see cref="IEnvironmentProtector"/>) into the protected form. It is not an EF migration, because it needs the
/// key ring; it runs at every start of the Deploy API, right after the schema migrations, and is idempotent: a database with nothing to rewrite is read once and not written.
///
/// Safe by construction:
/// <list type="bullet">
///   <item>One row at a time, each write guarded by the value that was read (a row changed in the meantime is skipped and found at the next start).</item>
///   <item>The protected value is read back BEFORE the row is written; a value that does not read back is never stored.</item>
///   <item>The row's other columns are not touched, so no status, limit, timestamp or revision changes.</item>
///   <item>Fail closed: when the key ring cannot protect (<see cref="EnvironmentProtectionException"/>) the exception escapes and the Deploy API does not start.
///     A row whose clear-text environment is itself unreadable cannot be rewritten; it is logged (by deployment, never with content) and left as it is.</item>
///   <item>The saved previous configuration of an interrupted update carries the same environment; it is rewritten too, or a rollback would bring clear text back.</item>
/// </list>
/// Deleted deployments are included: their rows keep an environment too.
/// </summary>
public static class EnvironmentEncryptionMigration
{
    /// <returns>How many rows were rewritten.</returns>
    public static async Task<int> RunAsync(DeployDbContext db, IEnvironmentProtector protector, ILogger logger, CancellationToken ct)
    {
        var rows = await db.Deployments.AsNoTracking()
            .Select(d => new { d.DeploymentId, d.EnvVarsJson, d.PreviousConfigJson })
            .ToListAsync(ct);

        var rewritten = 0;
        var unreadable = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();

            string? newEnv = null;
            if (!protector.IsProtected(row.EnvVarsJson))
            {
                try { newEnv = Reprotect(protector, row.EnvVarsJson); }
                catch (EnvironmentProtectionException) when (!IsKeyRingProblem(protector))
                {
                    unreadable++;
                    logger.LogError("Deployment {DeploymentId}: its stored environment is in the clear and cannot be read, so it cannot be protected. It is left as it is and needs an operator.", row.DeploymentId);
                    continue;
                }
            }

            string? newPrevious = null;
            if (DeploymentConfig.TryParse(row.PreviousConfigJson) is { } previous && !protector.IsProtected(previous.EnvVarsJson))
            {
                try { newPrevious = (previous with { EnvVarsJson = Reprotect(protector, previous.EnvVarsJson) }).ToJson(); }
                catch (EnvironmentProtectionException) when (!IsKeyRingProblem(protector))
                {
                    unreadable++;
                    logger.LogError("Deployment {DeploymentId}: the environment saved for its interrupted update is in the clear and cannot be read, so it cannot be protected. It is left as it is and needs an operator.", row.DeploymentId);
                    continue;
                }
            }

            if (newEnv is null && newPrevious is null) continue;

            var env = newEnv ?? row.EnvVarsJson;
            var prev = newPrevious ?? row.PreviousConfigJson;
            var oldEnv = row.EnvVarsJson;
            var oldPrev = row.PreviousConfigJson;
            var changed = await db.Deployments
                .Where(d => d.DeploymentId == row.DeploymentId && d.EnvVarsJson == oldEnv && d.PreviousConfigJson == oldPrev)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.EnvVarsJson, env)
                    .SetProperty(d => d.PreviousConfigJson, prev), ct);
            rewritten += changed;
        }

        if (rewritten > 0) logger.LogWarning("Protected the stored environment of {Count} deployment(s) that were saved in the clear.", rewritten);
        if (unreadable > 0) logger.LogError("{Count} deployment(s) have a clear-text environment that could not be read and was left as it is.", unreadable);
        return rewritten;
    }

    /// <summary>Protects a legacy value and proves it reads back identical before it is returned.</summary>
    private static string Reprotect(IEnvironmentProtector protector, string legacy)
    {
        var environment = protector.Unprotect(legacy);
        var stored = protector.Protect(environment);
        var back = protector.Unprotect(stored);
        if (back.Count != environment.Count || environment.Any(kv => !back.TryGetValue(kv.Key, out var value) || value != kv.Value))
            throw new EnvironmentProtectionException("The protected environment did not read back identical; it was not stored.");
        return stored;
    }

    /// <summary>
    /// Tells a key ring that cannot work (the migration must stop: fail closed) from one clear-text value that is merely damaged (that row is skipped). Decided by asking the
    /// key ring to do a round trip: if that works, the problem is the value.
    /// </summary>
    private static bool IsKeyRingProblem(IEnvironmentProtector protector)
    {
        try { protector.SelfTest(); return false; }
        catch (EnvironmentProtectionException) { return true; }
    }
}
