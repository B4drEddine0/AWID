using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Awid.Deploy.Data;

public enum AddressChangeOutcome { Changed, Unchanged, InUse, NotFound }

/// <param name="Before">The row as it was before the change (to undo it).</param>
public sealed record AddressChangeResult(AddressChangeOutcome Outcome, Deployment? Before = null);

/// <summary>
/// Which deployment holds which subdomain. A deployment holds its current subdomain, the one it was recently moved away from (until the Runtime Manager was told to drop it) and its
/// NAME, always: the name is where it was first served, so links to it can never start to show somebody else's app, and its owner can always go back.
/// </summary>
public interface IAddressStore
{
    /// <summary>The id of the active deployment that holds a subdomain, other than <paramref name="except"/>; null when it is free.</summary>
    Task<string?> HolderAsync(string subdomain, string? except, CancellationToken ct);

    /// <summary>Moves a deployment to <paramref name="subdomain"/> when nobody else holds it, keeping the previous one until <paramref name="previousUntil"/>. Atomic across all users.</summary>
    Task<AddressChangeResult> ChangeAsync(string deploymentId, Guid userId, string subdomain, string publicUrl, DateTimeOffset previousUntil, CancellationToken ct);

    /// <summary>Puts the address fields of <paramref name="before"/> back, if the deployment is still at <paramref name="failed"/>.</summary>
    Task RestoreAsync(Deployment before, string failed, CancellationToken ct);

    /// <summary>Gives up the previous subdomain (the Runtime Manager no longer serves it), if it is still <paramref name="previous"/>.</summary>
    Task ReleasePreviousAsync(string deploymentId, string previous, CancellationToken ct);
}

public sealed class AddressStore(DeployDbContext db) : IAddressStore
{
    /// <summary>One lock for every claim of a subdomain (a creation, a change), across all users: they are rare, and "is it free" and "take it" must be one step.</summary>
    internal static Task LockAsync(DeployDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('awid-deploy-address', 0))", ct);

    internal static Task<string?> HolderAsync(DeployDbContext db, string subdomain, string? except, CancellationToken ct) =>
        db.Deployments.AsNoTracking()
            .Where(d => d.StoppedAt == null && d.DeploymentId != except && (d.Name == subdomain || d.Subdomain == subdomain || d.PreviousSubdomain == subdomain))
            .Select(d => d.DeploymentId).FirstOrDefaultAsync(ct)!;

    public Task<string?> HolderAsync(string subdomain, string? except, CancellationToken ct) => HolderAsync(db, subdomain, except, ct);

    public async Task<AddressChangeResult> ChangeAsync(string deploymentId, Guid userId, string subdomain, string publicUrl, DateTimeOffset previousUntil, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockAsync(db, ct);

        var row = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.DeploymentId == deploymentId && d.UserId == userId && d.StoppedAt == null, ct);
        if (row is null) return new(AddressChangeOutcome.NotFound);
        if (row.CurrentSubdomain == subdomain) return new(AddressChangeOutcome.Unchanged, row);
        if (await HolderAsync(db, subdomain, deploymentId, ct) is not null) return new(AddressChangeOutcome.InUse, row);

        try
        {
            await db.Deployments.Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null).ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Subdomain, subdomain)
                .SetProperty(d => d.PreviousSubdomain, row.CurrentSubdomain)
                .SetProperty(d => d.PreviousSubdomainUntil, previousUntil)
                .SetProperty(d => d.PublicUrl, publicUrl), ct);
            await tx.CommitAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new(AddressChangeOutcome.InUse, row);
        }
        return new(AddressChangeOutcome.Changed, row);
    }

    public Task RestoreAsync(Deployment before, string failed, CancellationToken ct) =>
        db.Deployments.Where(d => d.DeploymentId == before.DeploymentId && d.Subdomain == failed).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.Subdomain, before.Subdomain)
            .SetProperty(d => d.PreviousSubdomain, before.PreviousSubdomain)
            .SetProperty(d => d.PreviousSubdomainUntil, before.PreviousSubdomainUntil)
            .SetProperty(d => d.PublicUrl, before.PublicUrl), ct);

    public Task ReleasePreviousAsync(string deploymentId, string previous, CancellationToken ct) =>
        db.Deployments.Where(d => d.DeploymentId == deploymentId && d.PreviousSubdomain == previous).ExecuteUpdateAsync(s => s
            .SetProperty(d => d.PreviousSubdomain, (string?)null)
            .SetProperty(d => d.PreviousSubdomainUntil, (DateTimeOffset?)null), ct);
}
