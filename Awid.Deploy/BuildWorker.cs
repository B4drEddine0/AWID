using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// Runs the queued image builds, one at a time: a push credential for the owner's images from the Core, the build on the Runtime Manager, then an ordinary update of the deployment with the
/// image it made (environment, address and limits untouched; health-checked, and the previous version comes back when the new one does not start). Until that moment the running version is
/// not touched by anything here, so a build that fails changes nothing.
/// </summary>
public sealed class BuildWorker(IServiceScopeFactory scopes, BuildSignal signal, TimeProvider time, ILogger<BuildWorker> logger) : BackgroundService
{
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    internal TimeSpan IdleInterval { get; init; } = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(30);
    private DateTimeOffset _swept;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await SafelyAsync(RecoverAsync, "recovering interrupted builds", stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            await SafelyAsync(async (sp, ct) => worked = await RunNextAsync(sp, ct), "running an image build", stoppingToken);
            if (time.GetUtcNow() - _swept > TimeSpan.FromMinutes(10))
            {
                _swept = time.GetUtcNow();
                await SafelyAsync(SweepAsync, "removing the sources of deleted deployments", stoppingToken);
            }
            if (!worked) await signal.WaitAsync(IdleInterval, stoppingToken);
        }
    }

    private async Task SafelyAsync(Func<IServiceProvider, CancellationToken, Task> work, string what, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await work(scope.ServiceProvider, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogError(ex, "BuildWorker: {What} failed", what); }
    }

    /// <summary>What an earlier process was doing: a build starts again; a deployment is finished (or undone) by the recovery of updates, and the build cannot know which.</summary>
    internal async Task RecoverAsync(IServiceProvider sp, CancellationToken ct)
    {
        var store = sp.GetRequiredService<IBuildStore>();
        foreach (var build in await store.UnfinishedAsync(ct))
        {
            if (build.Status == BuildStatuses.Building) await store.MoveAsync(build.Id, BuildStatuses.Building, BuildStatuses.Queued, time.GetUtcNow(), ct);
            else await store.FinishAsync(build.Id, BuildStatuses.Failed, "The platform restarted while the new image was being deployed. Build again if your app does not show the new values.", null, time.GetUtcNow(), ct);
        }
    }

    internal static async Task SweepAsync(IServiceProvider sp, CancellationToken ct)
    {
        var store = sp.GetRequiredService<IBuildStore>();
        var archive = sp.GetRequiredService<SourceArchive>();
        foreach (var id in await store.SourcesOfDeletedAsync(ct))
            if (await store.RemoveSourceAsync(id, ct) is { } file) archive.Delete(file);
        archive.Sweep(await store.SourceFilesAsync(ct));
    }

    /// <summary>Takes the oldest queued build through to its end. False: nothing was done (none waits, or it must wait longer).</summary>
    internal async Task<bool> RunNextAsync(IServiceProvider sp, CancellationToken ct)
    {
        var store = sp.GetRequiredService<IBuildStore>();
        if (await store.NextQueuedAsync(ct) is not { } build) return false;

        var repo = sp.GetRequiredService<IDeploymentRepository>();
        var history = sp.GetRequiredService<DeploymentHistory>();
        var deployment = await repo.GetAsync(build.DeploymentId, ct);
        string? error;
        try
        {
            error = deployment is null || deployment.StoppedAt is not null ? "The deployment was deleted." : await RunAsync(sp, build, deployment, store, repo, ct);
        }
        catch (RetryLaterException ex)
        {
            if (time.GetUtcNow() - build.CreatedAt < GiveUpAfter)
            {
                await store.MoveAsync(build.Id, BuildStatuses.Building, BuildStatuses.Queued, time.GetUtcNow(), ct);
                logger.LogInformation("Build {BuildId} waits: {Reason}", build.Id, ex.Message);
                return false;
            }
            error = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Build {BuildId} of deployment {DeploymentId} failed unexpectedly", build.Id, build.DeploymentId);
            error = "The build could not be completed. Your app was not changed. Try again.";
        }

        if (error is not null && await store.FinishAsync(build.Id, BuildStatuses.Failed, error, null, time.GetUtcNow(), ct) && deployment is not null)
            await history.RecordAsync(deployment, DeploymentEventTypes.BuildFailed, DeploymentActors.System, error);
        await store.PruneAsync(build.DeploymentId, 20, ct);
        return true;
    }

    private sealed class RetryLaterException(string message) : Exception(message);

    /// <summary>Null: it succeeded, or it was cancelled (then it has already ended). Otherwise why it failed.</summary>
    private async Task<string?> RunAsync(IServiceProvider sp, ImageBuild build, Deployment deployment, IBuildStore store, IDeploymentRepository repo, CancellationToken ct)
    {
        var options = sp.GetRequiredService<IOptions<DeployOptions>>().Value;
        var service = sp.GetRequiredService<BuildService>();
        var protector = sp.GetRequiredService<IEnvironmentProtector>();
        var credentials = sp.GetRequiredService<IPushCredentials>();
        var builder = sp.GetRequiredService<IImageBuildClient>();
        var archive = sp.GetRequiredService<SourceArchive>();

        var source = await store.GetSourceAsync(deployment.DeploymentId, ct);
        var (state, why) = await service.StateAsync(deployment, source, ct);
        if (state == AutomaticBuilds.Unavailable) throw new RetryLaterException(why!);
        if (state != AutomaticBuilds.Ready) return why;

        // The dashboard's variables win over what the push recorded: they are what its owner just changed. A secret never becomes an argument of the same name.
        var plain = EnvironmentMeta.PlainNames(deployment.BuildEnvMetaJson);
        var variables = service.Variables(deployment);
        var args = protector.Unprotect(source!.ArgsJson);
        foreach (var (name, value) in variables)
            if (plain.Contains(name)) args[name] = value; else args.Remove(name);
        var secrets = variables.Where(v => !plain.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);

        PushCredential credential;
        try { credential = await credentials.IssueAsync(deployment.UserId, ct); }
        catch (PushCredentialException ex) when (ex.Retry) { throw new RetryLaterException(ex.Message); }
        catch (PushCredentialException ex) { return ex.Message; }

        var runtimeBuildId = Guid.NewGuid().ToString("N");
        BuildStatusResponse result;
        try
        {
            if (!await store.MoveAsync(build.Id, BuildStatuses.Queued, BuildStatuses.Building, time.GetUtcNow(), ct)) return null;   // cancelled meanwhile
            var spec = new BuildSpec
            {
                Destination = $"{credential.RepositoryPrefix}/{deployment.Name}:rebuild-{time.GetUtcNow():yyyyMMddHHmmss}",
                RegistryHost = credential.Registry, RegistryUsername = credential.Username, RegistryPassword = credential.Password, Args = args, Secrets = secrets,
            };
            try { await builder.StartBuildAsync(runtimeBuildId, spec, (stream, t) => archive.ReadAsync(deployment.DeploymentId, source.FileName, stream, t), ct); }
            catch (RuntimeException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.ServiceUnavailable)
            {
                throw new RetryLaterException("The builder is busy. Try again in a few minutes.");
            }

            if (await FollowAsync(store, builder, build, runtimeBuildId, ct) is not { } finished) return null;   // cancelled
            result = finished;
        }
        finally
        {
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await credentials.RevokeAsync(deployment.UserId, credential.CredentialId, bounded.Token); }
            catch (Exception ex) { logger.LogWarning(ex, "The push credential of build {BuildId} could not be revoked; it expires by itself.", build.Id); }
        }

        if (result.State != BuildState.Succeeded || result.Digest is null) return result.Error ?? "The build failed.";

        // ---- deploy it -----------------------------------------------------------------------------------------------------------------------
        var image = $"{options.AcrHostname}/{deployment.UserId:D}/{deployment.Name}@{result.Digest}";
        if (await repo.GetAsync(deployment.DeploymentId, ct) is not { StoppedAt: null } current) return "The deployment was deleted.";
        if (current.ImageRef != source.ImageRef) return "Another version was deployed while this image was being built, so it was not used.";
        if (!await store.MoveAsync(build.Id, BuildStatuses.Building, BuildStatuses.Deploying, time.GetUtcNow(), ct)) return null;

        var outcome = await sp.GetRequiredService<DeploymentUpdater>()
            .UpdateAsync(current.UserId, current.DeploymentId, current.Name, DeploymentConfig.From(current) with { ImageRef = image }, ct, keepEnvironment: true);
        var history = sp.GetRequiredService<DeploymentHistory>();
        if (outcome.Kind != UpdateKind.Updated)
        {
            await DeployEndpoints.RecordOutcomeAsync(history, current, outcome, "update", DeploymentActors.System);
            return outcome.Kind switch
            {
                UpdateKind.Refused when outcome.Begin == UpdateBeginOutcome.AlreadyUpdating => "The image was built, but another change of the deployment was in progress. Build again.",
                UpdateKind.Refused when outcome.Begin == UpdateBeginOutcome.Stopped => "The image was built, but the deployment was stopped meanwhile. Start it, then build again.",
                UpdateKind.RolledBack => "The image was built, but the new version did not start, so the previous one was restored. Look at the logs of your app.",
                UpdateKind.Deleted => "The deployment was deleted.",
                _ => "The image was built, but it could not be deployed. Your previous version was kept.",
            };
        }

        // The source now belongs to the new image; the variables it was built with are no longer waiting.
        source.ImageRef = image;
        await store.SaveSourceAsync(source, CancellationToken.None);
        await store.MarkVariablesBuiltAsync(current.DeploymentId, deployment.BuildEnvJson, CancellationToken.None);
        await store.FinishAsync(build.Id, BuildStatuses.Succeeded, null, image, time.GetUtcNow(), CancellationToken.None);
        await history.RecordAsync(current, DeploymentEventTypes.BuildSucceeded, DeploymentActors.System, "A new image was built with the current build variables and deployed.");
        logger.LogInformation("Build {BuildId}: deployment {DeploymentId} ({Name}) runs the new image.", build.Id, current.DeploymentId, current.Name);
        return null;
    }

    /// <summary>Waits for the Runtime Manager's build, keeping its log in the row. Null: the build was cancelled.</summary>
    private async Task<BuildStatusResponse?> FollowAsync(IBuildStore store, IImageBuildClient builder, ImageBuild build, string runtimeBuildId, CancellationToken ct)
    {
        var saved = "";
        var failures = 0;
        while (true)
        {
            await Task.Delay(PollInterval, ct);
            if (await store.GetBuildAsync(build.Id, ct) is not { Status: BuildStatuses.Building })
            {
                try { await builder.CancelBuildAsync(runtimeBuildId, ct); }
                catch (RuntimeException ex) { logger.LogWarning(ex, "Build {BuildId} could not be cancelled at the Runtime Manager; it ends by itself.", build.Id); }
                return null;
            }

            BuildStatusResponse? status;
            try
            {
                status = await builder.GetBuildAsync(runtimeBuildId, ct);
                failures = 0;
            }
            catch (RuntimeException) when (++failures < 30) { continue; }
            if (status is null) return new(runtimeBuildId, BuildState.Failed, null, "The builder was restarted during the build. Try again.", saved);
            if (status.Log != saved) await store.SaveLogAsync(build.Id, saved = status.Log, ct);
            if (status.State != BuildState.Running) return status;
        }
    }
}
