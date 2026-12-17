using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Runtime;

namespace Awid.Tests.Deploy;

/// <summary>The Runtime Manager's builder as the Deploy API sees it: records what it was given, and ends each build as the test says.</summary>
internal sealed class FakeImageBuilder : IImageBuildClient
{
    public bool Enabled { get; set; } = true;
    public List<(string Id, BuildSpec Spec, byte[] Source)> Started { get; } = [];
    public List<string> Cancelled { get; } = [];
    public Exception? StartFailure { get; set; }

    /// <summary>What a status read answers; default: it succeeded.</summary>
    public Func<string, BuildStatusResponse?>? Status { get; set; }
    public static string Digest { get; } = "sha256:" + new string('e', 64);

    public Task<bool> BuilderEnabledAsync(CancellationToken ct) => Task.FromResult(Enabled);

    public async Task StartBuildAsync(string buildId, BuildSpec spec, Func<Stream, CancellationToken, Task> writeSource, CancellationToken ct)
    {
        if (StartFailure is { } failure) throw failure;
        using var source = new MemoryStream();
        await writeSource(source, ct);
        Started.Add((buildId, spec, source.ToArray()));
    }

    public Task<BuildStatusResponse?> GetBuildAsync(string buildId, CancellationToken ct) =>
        Task.FromResult(Status is null ? new BuildStatusResponse(buildId, BuildState.Succeeded, Digest, null, "==> RUN npm run build\ndone\n") : Status(buildId));

    public Task CancelBuildAsync(string buildId, CancellationToken ct) { Cancelled.Add(buildId); return Task.CompletedTask; }
}

internal sealed class FakePushCredentials : IPushCredentials
{
    public int Issued { get; private set; }
    public List<Guid> Revoked { get; } = [];
    public Exception? Failure { get; set; }
    public string Host { get; set; } = DeployApp.AcrHost;

    public Task<PushCredential> IssueAsync(Guid userId, CancellationToken ct)
    {
        if (Failure is { } failure) return Task.FromException<PushCredential>(failure);
        Issued++;
        return Task.FromResult(new PushCredential(Guid.NewGuid(), Host, "awid-t", "push-password-123", $"{Host}/{userId:D}"));
    }

    public Task RevokeAsync(Guid userId, Guid credentialId, CancellationToken ct) { Revoked.Add(credentialId); return Task.CompletedTask; }
}

internal static class SourceArchives
{
    public const string Dockerfile = "FROM node:24\nARG NEXT_PUBLIC_API\nARG COMMON=x\nRUN --mount=type=secret,id=NPM_TOKEN npm ci\nCOPY . .\n";

    /// <summary>An archive as <c>awid deploy push --save-source</c> makes it.</summary>
    public static byte[] Make(string image, Dictionary<string, string>? args = null, string[]? secrets = null, string dockerfile = Dockerfile, Action<TarWriter>? more = null)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax))
        {
            void File(string name, string text) => tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            File("source.json", JsonSerializer.Serialize(new { image, args = args ?? [], secrets = secrets ?? [] }));
            File("Dockerfile", dockerfile);
            File("context/package.json", "{}");
            more?.Invoke(tar);
        }
        return stream.ToArray();
    }

    public static async Task<HttpResponseMessage> PutAsync(DeployApp app, string id, byte[] archive)
    {
        using var request = app.Request(HttpMethod.Put, $"/api/deploy/deployments/{id}/source");
        request.Content = new ByteArrayContent(archive);
        return await app.Client.SendAsync(request);
    }
}

/// <summary>No build variables, no saved source, no builds: the store of a <see cref="DeployApp"/> without a database. Builds themselves are tested against the real one.</summary>
internal sealed class NoBuildStore : IBuildStore
{
    public Task<bool> SaveVariablesAsync(string deploymentId, string? expectedJson, string? expectedMeta, string? json, string? meta, CancellationToken ct) => throw new NotSupportedException();
    public Task MarkVariablesBuiltAsync(string deploymentId, string? json, CancellationToken ct) => Task.CompletedTask;
    public Task<SavedSource?> GetSourceAsync(string deploymentId, CancellationToken ct) => Task.FromResult<SavedSource?>(null);
    public Task<string?> SaveSourceAsync(SavedSource source, CancellationToken ct) => throw new NotSupportedException();
    public Task<string?> RemoveSourceAsync(string deploymentId, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<List<string>> SourcesOfDeletedAsync(CancellationToken ct) => Task.FromResult<List<string>>([]);
    public Task<HashSet<string>> SourceFilesAsync(CancellationToken ct) => Task.FromResult<HashSet<string>>([]);
    public Task<EnqueueOutcome> EnqueueAsync(ImageBuild build, int maxPerHour, CancellationToken ct) => throw new NotSupportedException();
    public Task<List<ImageBuild>> RecentAsync(string deploymentId, int count, CancellationToken ct) => Task.FromResult<List<ImageBuild>>([]);
    public Task<ImageBuild?> GetBuildAsync(string buildId, CancellationToken ct) => Task.FromResult<ImageBuild?>(null);
    public Task<ImageBuild?> NextQueuedAsync(CancellationToken ct) => Task.FromResult<ImageBuild?>(null);
    public Task<bool> MoveAsync(string buildId, string from, string to, DateTimeOffset at, CancellationToken ct) => Task.FromResult(false);
    public Task SaveLogAsync(string buildId, string log, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> FinishAsync(string buildId, string status, string? error, string? imageRef, DateTimeOffset at, CancellationToken ct) => Task.FromResult(false);
    public Task<List<ImageBuild>> UnfinishedAsync(CancellationToken ct) => Task.FromResult<List<ImageBuild>>([]);
    public Task PruneAsync(string deploymentId, int keep, CancellationToken ct) => Task.CompletedTask;
}
