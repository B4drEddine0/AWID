using Awid.Deploy.Data;
using Microsoft.EntityFrameworkCore;

namespace Awid.Deploy;

/// <summary>What to list from the activity history. Every filter is optional; results are newest first.</summary>
public sealed record DeploymentEventQuery
{
    public string? DeploymentId { get; init; }
    public Guid? UserId { get; init; }
    public IReadOnlyCollection<string>? Types { get; init; }

    /// <summary>A case-insensitive search in the deployment name and the message.</summary>
    public string? Text { get; init; }

    /// <summary>Only events with a smaller id (paging backwards).</summary>
    public long? BeforeId { get; init; }

    /// <summary>Only events with a larger id (what is new since the last look).</summary>
    public long? AfterId { get; init; }

    public DateTimeOffset? Since { get; init; }
    public int Limit { get; init; } = 50;
}

/// <summary>The activity history of deployments (<see cref="DeploymentEvent"/>). Append-only.</summary>
public interface IDeploymentEventStore
{
    Task AppendAsync(DeploymentEvent entry, CancellationToken ct);
    Task<List<DeploymentEvent>> ListAsync(DeploymentEventQuery query, CancellationToken ct);
}

public sealed class DeploymentEventStore(DeployDbContext db) : IDeploymentEventStore
{
    public async Task AppendAsync(DeploymentEvent entry, CancellationToken ct)
    {
        db.DeploymentEvents.Add(entry);
        try { await db.SaveChangesAsync(ct); }
        finally { db.Entry(entry).State = EntityState.Detached; }
    }

    public Task<List<DeploymentEvent>> ListAsync(DeploymentEventQuery query, CancellationToken ct)
    {
        var q = db.DeploymentEvents.AsNoTracking().AsQueryable();
        if (query.DeploymentId is { } id) q = q.Where(e => e.DeploymentId == id);
        if (query.UserId is { } user) q = q.Where(e => e.UserId == user);
        if (query.Types is { Count: > 0 } types) q = q.Where(e => types.Contains(e.Type));
        if (query.BeforeId is { } before) q = q.Where(e => e.Id < before);
        if (query.AfterId is { } after) q = q.Where(e => e.Id > after);
        if (query.Since is { } since) q = q.Where(e => e.CreatedAt >= since);
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var pattern = "%" + EscapeLike(query.Text.Trim()) + "%";
            q = q.Where(e => EF.Functions.ILike(e.DeploymentName, pattern, "\\") || (e.Message != null && EF.Functions.ILike(e.Message, pattern, "\\")));
        }
        return q.OrderByDescending(e => e.Id).Take(Math.Clamp(query.Limit, 1, 500)).ToListAsync(ct);
    }

    internal static string EscapeLike(string text) => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}

/// <summary>An in-memory history with the same semantics (append-only, newest first). For tests and for a host without a database.</summary>
public sealed class InMemoryDeploymentEventStore : IDeploymentEventStore
{
    private readonly object _sync = new();
    private readonly List<DeploymentEvent> _all = [];
    private long _next;

    public IReadOnlyList<DeploymentEvent> All { get { lock (_sync) return [.. _all]; } }

    public Task AppendAsync(DeploymentEvent entry, CancellationToken ct)
    {
        lock (_sync)
        {
            entry.Id = ++_next;
            _all.Add(entry);
        }
        return Task.CompletedTask;
    }

    public Task<List<DeploymentEvent>> ListAsync(DeploymentEventQuery query, CancellationToken ct)
    {
        lock (_sync)
        {
            IEnumerable<DeploymentEvent> q = _all;
            if (query.DeploymentId is { } id) q = q.Where(e => e.DeploymentId == id);
            if (query.UserId is { } user) q = q.Where(e => e.UserId == user);
            if (query.Types is { Count: > 0 } types) q = q.Where(e => types.Contains(e.Type));
            if (query.BeforeId is { } before) q = q.Where(e => e.Id < before);
            if (query.AfterId is { } after) q = q.Where(e => e.Id > after);
            if (query.Since is { } since) q = q.Where(e => e.CreatedAt >= since);
            if (!string.IsNullOrWhiteSpace(query.Text))
            {
                var t = query.Text.Trim();
                q = q.Where(e => e.DeploymentName.Contains(t, StringComparison.OrdinalIgnoreCase) || (e.Message?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false));
            }
            return Task.FromResult(q.OrderByDescending(e => e.Id).Take(Math.Clamp(query.Limit, 1, 500)).ToList());
        }
    }
}

/// <summary>Writes history entries. A failure to write one is logged and never fails the operation it describes (that has already happened).</summary>
public sealed class DeploymentHistory(IDeploymentEventStore store, TimeProvider time, ILogger<DeploymentHistory> logger)
{
    public async Task RecordAsync(Deployment deployment, string type, string actor, string? message = null) =>
        await RecordAsync(deployment.DeploymentId, deployment.UserId, deployment.Name, type, actor, message);

    public async Task RecordAsync(string deploymentId, Guid userId, string name, string type, string actor, string? message = null)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await store.AppendAsync(new DeploymentEvent
            {
                DeploymentId = deploymentId, UserId = userId, DeploymentName = name, Type = type, Actor = actor,
                Message = message is { Length: > 1000 } ? message[..1000] : message,
                CreatedAt = time.GetUtcNow(),
            }, deadline.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record the {Type} event of deployment {DeploymentId} in its history.", type, deploymentId);
        }
    }
}
