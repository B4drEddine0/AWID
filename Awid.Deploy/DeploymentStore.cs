using System.Collections.Concurrent;

namespace Awid.Deploy;

/// <summary>
/// Thread-safe in-memory store of deployments owned by each user.
/// Not persisted — rediscoverable from the Runtime Manager on restart.
/// </summary>
public sealed class DeploymentStore
{
    private readonly ConcurrentDictionary<string, DeploymentRecord> _byDeploymentId = new();

    public DeploymentRecord? Get(string deploymentId) =>
        _byDeploymentId.TryGetValue(deploymentId, out var r) ? r : null;

    public IReadOnlyList<DeploymentRecord> GetForUser(Guid userId) =>
        [.. _byDeploymentId.Values.Where(r => r.UserId == userId)];

    public int CountForUser(Guid userId) =>
        _byDeploymentId.Values.Count(r => r.UserId == userId);

    public void Add(DeploymentRecord record) =>
        _byDeploymentId[record.DeploymentId] = record;

    public bool Remove(string deploymentId) =>
        _byDeploymentId.TryRemove(deploymentId, out _);
}

public sealed record DeploymentRecord
{
    public required string DeploymentId { get; init; }
    public required string DeploymentName { get; init; }
    public required Guid UserId { get; init; }
    public required string ImageRef { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string PublicUrl { get; init; }
}
