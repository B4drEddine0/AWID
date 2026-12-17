namespace Awid.Deploy.Data;

/// <summary>One automatic image build of a deployment: started by a change of its build variables (or by its owner), from the source saved with the last push.</summary>
public sealed class ImageBuild
{
    /// <summary>32 hex characters.</summary>
    public required string Id { get; set; }
    public required string DeploymentId { get; set; }
    public required Guid UserId { get; set; }

    /// <summary>One of <see cref="BuildStatuses"/>.</summary>
    public required string Status { get; set; }

    /// <summary>The image the deployment ran when the build started (the one its source was saved with).</summary>
    public string? BaseImageRef { get; set; }

    /// <summary>The image it built and pushed.</summary>
    public string? ImageRef { get; set; }

    /// <summary>Why it failed or was cancelled, in words for its owner.</summary>
    public string? Error { get; set; }

    /// <summary>The build's output (secret values removed by the Runtime Manager before it got here).</summary>
    public string Log { get; set; } = "";

    public required DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

public static class BuildStatuses
{
    public const string Queued = "queued", Building = "building", Deploying = "deploying", Succeeded = "succeeded", Failed = "failed", Canceled = "canceled";
}

/// <summary>The source of a deployment, saved by its owner's <c>awid deploy push --save-source</c>. The archive itself is an encrypted file (<see cref="Awid.Deploy.SourceArchive"/>).</summary>
public sealed class SavedSource
{
    public required string DeploymentId { get; set; }
    public required Guid UserId { get; set; }

    /// <summary>The image that was built from it: an automatic rebuild only ever replaces this image, never a newer one that came without its source.</summary>
    public required string ImageRef { get; set; }
    public required string FileName { get; set; }
    public long SizeBytes { get; set; }

    /// <summary>The build arguments of that push (from awid.toml and the command line), in the stored (protected) form of an environment.</summary>
    public required string ArgsJson { get; set; }

    /// <summary>Names the Dockerfile reads, and the names of the build secrets that push used (<see cref="SourceNames"/> as JSON).</summary>
    public required string NamesJson { get; set; }
    public required DateTimeOffset SavedAt { get; set; }
}

/// <param name="Args">Names the Dockerfile declares with ARG.</param>
/// <param name="Secrets">Ids the Dockerfile mounts with <c>--mount=type=secret</c>.</param>
/// <param name="PushSecrets">The names of the build secrets the push took from its own machine (awid.toml).</param>
public sealed record SourceNames(IReadOnlyList<string> Args, IReadOnlyList<string> Secrets, IReadOnlyList<string> PushSecrets);
