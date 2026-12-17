using Awid.Runtime;

namespace Awid.Deploy;

/// <summary>The Runtime Manager's image builds (<see cref="ImageBuilder"/>). Failures are <see cref="RuntimeException"/>, as everywhere.</summary>
public interface IImageBuildClient
{
    /// <summary>Whether the host builds images. False also when it cannot be asked.</summary>
    Task<bool> BuilderEnabledAsync(CancellationToken ct);

    /// <summary>Starts a build; <paramref name="writeSource"/> writes the source archive. 409: another build runs.</summary>
    Task StartBuildAsync(string buildId, BuildSpec spec, Func<Stream, CancellationToken, Task> writeSource, CancellationToken ct);

    /// <summary>Null: the Runtime Manager does not know the build (it was restarted).</summary>
    Task<BuildStatusResponse?> GetBuildAsync(string buildId, CancellationToken ct);
    Task CancelBuildAsync(string buildId, CancellationToken ct);
}

/// <summary>A short-lived permission to push to one user's images, from the Core.</summary>
public sealed record PushCredential(Guid CredentialId, string Registry, string Username, string Password, string RepositoryPrefix)
{
    public override string ToString() => $"PushCredential {{ {CredentialId} }}";   // never the password
}

/// <summary>The Core did not give a credential now; <see cref="Retry"/>: waiting helps (one is in use, the registry is busy).</summary>
public sealed class PushCredentialException(string message, bool retry) : Exception(message)
{
    public bool Retry { get; } = retry;
}

public interface IPushCredentials
{
    Task<PushCredential> IssueAsync(Guid userId, CancellationToken ct);
    Task RevokeAsync(Guid userId, Guid credentialId, CancellationToken ct);
}
