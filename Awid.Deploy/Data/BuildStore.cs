using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Awid.Deploy.Data;

public enum EnqueueOutcome { Queued, RateLimited }

/// <summary>Build variables, saved sources and image builds in the database.</summary>
public interface IBuildStore
{
    /// <summary>Writes the build variables if they are still what the caller read (false: somebody saved first) and marks them as not yet built into the running image.</summary>
    Task<bool> SaveVariablesAsync(string deploymentId, string? expectedJson, string? expectedMeta, string? json, string? meta, CancellationToken ct);

    /// <summary>The running image was built with the variables <paramref name="json"/>: nothing waits for a build any more, unless they changed since.</summary>
    Task MarkVariablesBuiltAsync(string deploymentId, string? json, CancellationToken ct);

    Task<SavedSource?> GetSourceAsync(string deploymentId, CancellationToken ct);

    /// <summary>Returns the file of the source it replaced, to be deleted.</summary>
    Task<string?> SaveSourceAsync(SavedSource source, CancellationToken ct);
    Task<string?> RemoveSourceAsync(string deploymentId, CancellationToken ct);

    /// <summary>The sources whose deployment is deleted.</summary>
    Task<List<string>> SourcesOfDeletedAsync(CancellationToken ct);
    Task<HashSet<string>> SourceFilesAsync(CancellationToken ct);

    /// <summary>Queues a build. One that waits or runs for the same deployment is cancelled: the new one carries the newer variables.</summary>
    Task<EnqueueOutcome> EnqueueAsync(ImageBuild build, int maxPerHour, CancellationToken ct);
    Task<List<ImageBuild>> RecentAsync(string deploymentId, int count, CancellationToken ct);
    Task<ImageBuild?> GetBuildAsync(string buildId, CancellationToken ct);
    Task<ImageBuild?> NextQueuedAsync(CancellationToken ct);

    /// <summary>Moves an unfinished build from one state to another; false when it is no longer in <paramref name="from"/> (it was cancelled).</summary>
    Task<bool> MoveAsync(string buildId, string from, string to, DateTimeOffset at, CancellationToken ct);
    Task SaveLogAsync(string buildId, string log, CancellationToken ct);

    /// <summary>Ends a build that has not ended yet.</summary>
    Task<bool> FinishAsync(string buildId, string status, string? error, string? imageRef, DateTimeOffset at, CancellationToken ct);

    /// <summary>At start: builds a previous process was running.</summary>
    Task<List<ImageBuild>> UnfinishedAsync(CancellationToken ct);
    Task PruneAsync(string deploymentId, int keep, CancellationToken ct);
}

public sealed class BuildStore(DeployDbContext db) : IBuildStore
{
    public async Task<bool> SaveVariablesAsync(string deploymentId, string? expectedJson, string? expectedMeta, string? json, string? meta, CancellationToken ct) =>
        await db.Deployments.Where(d => d.DeploymentId == deploymentId && d.StoppedAt == null && d.BuildEnvJson == expectedJson && d.BuildEnvMetaJson == expectedMeta)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.BuildEnvJson, json).SetProperty(d => d.BuildEnvMetaJson, meta).SetProperty(d => d.BuildEnvPending, true), ct) == 1;

    public Task MarkVariablesBuiltAsync(string deploymentId, string? json, CancellationToken ct) =>
        db.Deployments.Where(d => d.DeploymentId == deploymentId && d.BuildEnvJson == json && d.BuildEnvPending).ExecuteUpdateAsync(s => s.SetProperty(d => d.BuildEnvPending, false), ct);

    public Task<SavedSource?> GetSourceAsync(string deploymentId, CancellationToken ct) => db.SavedSources.AsNoTracking().FirstOrDefaultAsync(s => s.DeploymentId == deploymentId, ct);

    public async Task<string?> SaveSourceAsync(SavedSource source, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockAsync(source.DeploymentId, ct);
        var old = await db.SavedSources.AsNoTracking().Where(s => s.DeploymentId == source.DeploymentId).Select(s => s.FileName).FirstOrDefaultAsync(ct);
        await db.SavedSources.Where(s => s.DeploymentId == source.DeploymentId).ExecuteDeleteAsync(ct);
        db.SavedSources.Add(source);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.Entry(source).State = EntityState.Detached;
        return old;
    }

    public async Task<string?> RemoveSourceAsync(string deploymentId, CancellationToken ct)
    {
        var old = await db.SavedSources.AsNoTracking().Where(s => s.DeploymentId == deploymentId).Select(s => s.FileName).FirstOrDefaultAsync(ct);
        if (old is not null) await db.SavedSources.Where(s => s.DeploymentId == deploymentId && s.FileName == old).ExecuteDeleteAsync(ct);
        return old;
    }

    public Task<List<string>> SourcesOfDeletedAsync(CancellationToken ct) =>
        db.SavedSources.AsNoTracking().Where(s => !db.Deployments.Any(d => d.DeploymentId == s.DeploymentId && d.StoppedAt == null)).Select(s => s.DeploymentId).ToListAsync(ct);

    public async Task<HashSet<string>> SourceFilesAsync(CancellationToken ct) => [.. await db.SavedSources.AsNoTracking().Select(s => s.FileName).ToListAsync(ct)];

    public async Task<EnqueueOutcome> EnqueueAsync(ImageBuild build, int maxPerHour, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"awid-deploy-build-user-" + build.UserId.ToString("N")}, 0))", ct);
        await LockAsync(build.DeploymentId, ct);
        var since = build.CreatedAt.AddHours(-1);
        if (await db.ImageBuilds.CountAsync(b => b.UserId == build.UserId && b.CreatedAt > since && b.StartedAt != null, ct) >= maxPerHour) return EnqueueOutcome.RateLimited;

        await db.ImageBuilds.Where(b => b.DeploymentId == build.DeploymentId && (b.Status == BuildStatuses.Queued || b.Status == BuildStatuses.Building)).ExecuteUpdateAsync(s => s
            .SetProperty(b => b.Status, BuildStatuses.Canceled).SetProperty(b => b.Error, "A newer change replaced it.").SetProperty(b => b.FinishedAt, build.CreatedAt), ct);
        db.ImageBuilds.Add(build);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.Entry(build).State = EntityState.Detached;
        return EnqueueOutcome.Queued;
    }

    // Without the log: a list never carries it.
    public Task<List<ImageBuild>> RecentAsync(string deploymentId, int count, CancellationToken ct) =>
        db.ImageBuilds.AsNoTracking().Where(b => b.DeploymentId == deploymentId).OrderByDescending(b => b.CreatedAt).Take(count).Select(b => new ImageBuild
        {
            Id = b.Id, DeploymentId = b.DeploymentId, UserId = b.UserId, Status = b.Status, Error = b.Error, ImageRef = b.ImageRef, BaseImageRef = b.BaseImageRef,
            CreatedAt = b.CreatedAt, StartedAt = b.StartedAt, FinishedAt = b.FinishedAt,
        }).ToListAsync(ct);

    public Task<ImageBuild?> GetBuildAsync(string buildId, CancellationToken ct) => db.ImageBuilds.AsNoTracking().FirstOrDefaultAsync(b => b.Id == buildId, ct);

    public Task<ImageBuild?> NextQueuedAsync(CancellationToken ct) =>
        db.ImageBuilds.AsNoTracking().Where(b => b.Status == BuildStatuses.Queued).OrderBy(b => b.CreatedAt).FirstOrDefaultAsync(ct);

    public async Task<bool> MoveAsync(string buildId, string from, string to, DateTimeOffset at, CancellationToken ct) =>
        await db.ImageBuilds.Where(b => b.Id == buildId && b.Status == from)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, to).SetProperty(b => b.StartedAt, b => to == BuildStatuses.Queued ? null : b.StartedAt ?? at), ct) == 1;

    public Task SaveLogAsync(string buildId, string log, CancellationToken ct) =>
        db.ImageBuilds.Where(b => b.Id == buildId).ExecuteUpdateAsync(s => s.SetProperty(b => b.Log, log.Replace("\0", "")), ct);

    public async Task<bool> FinishAsync(string buildId, string status, string? error, string? imageRef, DateTimeOffset at, CancellationToken ct) =>
        await db.ImageBuilds.Where(b => b.Id == buildId && b.FinishedAt == null).ExecuteUpdateAsync(s => s
            .SetProperty(b => b.Status, status).SetProperty(b => b.Error, error != null && error.Length > 2000 ? error.Substring(0, 2000) : error)
            .SetProperty(b => b.ImageRef, imageRef).SetProperty(b => b.FinishedAt, at), ct) == 1;

    public Task<List<ImageBuild>> UnfinishedAsync(CancellationToken ct) =>
        db.ImageBuilds.AsNoTracking().Where(b => b.Status == BuildStatuses.Building || b.Status == BuildStatuses.Deploying).ToListAsync(ct);

    public async Task PruneAsync(string deploymentId, int keep, CancellationToken ct)
    {
        var old = await db.ImageBuilds.AsNoTracking().Where(b => b.DeploymentId == deploymentId && b.FinishedAt != null).OrderByDescending(b => b.CreatedAt).Skip(keep).Select(b => b.Id).ToListAsync(ct);
        if (old.Count > 0) await db.ImageBuilds.Where(b => old.Contains(b.Id)).ExecuteDeleteAsync(ct);
    }

    private Task LockAsync(string deploymentId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"awid-deploy-build-" + deploymentId}, 0))", ct);
}
