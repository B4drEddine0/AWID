using System.Text.Json;
using Awid.Deploy.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>Whether a change of the build variables rebuilds the image by itself.</summary>
public static class AutomaticBuilds
{
    public const string Ready = "ready", NoSource = "no_source", StaleSource = "stale_source", MissingSecrets = "missing_secrets", Stopped = "stopped", Unavailable = "unavailable";
}

public sealed record BuildVariableView(string Name, bool Secret, string? Value, bool? Used, bool OverridesPush);
public sealed record BuildView(string Id, string Status, string? Error, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);
public sealed record SourceView(DateTimeOffset SavedAt, long SizeBytes);
public sealed record AutomaticView(string State, string? Message);
public sealed record BuildVariablesView(IReadOnlyList<BuildVariableView> Variables, int Max, AutomaticView Automatic, bool Pending, SourceView? Source, IReadOnlyList<BuildView> Builds, string Revision);
public sealed record BuildVariablesChangeResponse(bool Changed, IReadOnlyList<string> Added, IReadOnlyList<string> Updated, IReadOnlyList<string> Removed, IReadOnlyList<string> NotFound, string? BuildId, string Message);

/// <summary>
/// Build variables: used when the IMAGE is built, never given to the running app. A plain one is a build argument (<c>ARG NAME</c>), a secret one a build secret
/// (<c>RUN --mount=type=secret,id=NAME</c>), which is in no layer, no history and no log. A change rebuilds the image from the source saved with the last push and deploys it as an
/// ordinary, health-checked update; without a saved source the variables are kept and used by the owner's next <c>awid deploy push</c>.
/// </summary>
public sealed class BuildService(
    IBuildStore store, IImageBuildClient builder, IEnvironmentProtector protector, SourceArchive archive, BuildSignal signal, DeploymentHistory history, IOptions<DeployOptions> options, TimeProvider time)
{
    public Dictionary<string, string> Variables(Deployment d) => d.BuildEnvJson is null ? new(StringComparer.Ordinal) : protector.Unprotect(d.BuildEnvJson);

    public async Task<(string State, string? Message)> StateAsync(Deployment d, SavedSource? source, CancellationToken ct)
    {
        if (!await builder.BuilderEnabledAsync(ct))
            return (AutomaticBuilds.Unavailable, "Automatic builds are not available right now. The variables are saved and are used by your next awid deploy push.");
        if (source is null || !archive.Exists(source.FileName))
            return (AutomaticBuilds.NoSource, "AWID does not have your source, so it cannot build the image for you. Run awid deploy push --save-source once: that push uses these variables, and later changes here build and deploy by themselves.");
        if (source.ImageRef != d.ImageRef)
            return (AutomaticBuilds.StaleSource, "The image that runs was deployed without its source. Run awid deploy push --save-source to build it with these variables.");
        if (d.StopRequestedAt is not null)
            return (AutomaticBuilds.Stopped, "The deployment is stopped. Start it, then build the image.");
        var missing = MissingSecrets(d, Names(source));
        return missing.Count > 0
            ? (AutomaticBuilds.MissingSecrets, $"Your last push used build secrets that only your computer has: {string.Join(", ", missing)}. Add them here as secret build variables, or push again.")
            : (AutomaticBuilds.Ready, null);
    }

    public static SourceNames Names(SavedSource source) => JsonSerializer.Deserialize<SourceNames>(source.NamesJson) ?? new([], [], []);

    private List<string> MissingSecrets(Deployment d, SourceNames names)
    {
        var plain = EnvironmentMeta.PlainNames(d.BuildEnvMetaJson);
        var secret = Variables(d).Keys.Where(n => !plain.Contains(n)).ToHashSet(StringComparer.Ordinal);
        return [.. names.PushSecrets.Where(n => !secret.Contains(n))];
    }

    /// <summary>Queues a build of the deployment as it is now. Null id: refused, with the reason.</summary>
    public async Task<(string? BuildId, string? Refusal)> EnqueueAsync(Deployment d, CancellationToken ct)
    {
        var source = await store.GetSourceAsync(d.DeploymentId, ct);
        var (state, message) = await StateAsync(d, source, ct);
        if (state != AutomaticBuilds.Ready) return (null, message);

        var build = new ImageBuild { Id = Guid.NewGuid().ToString("N"), DeploymentId = d.DeploymentId, UserId = d.UserId, Status = BuildStatuses.Queued, BaseImageRef = d.ImageRef, CreatedAt = time.GetUtcNow() };
        if (await store.EnqueueAsync(build, options.Value.BuildsPerUserPerHour, ct) == EnqueueOutcome.RateLimited)
            return (null, $"You started {options.Value.BuildsPerUserPerHour} builds in the last hour, which is the limit. The variables are saved: build the image later, or run awid deploy push.");
        signal.Nudge();
        await history.RecordAsync(d, DeploymentEventTypes.BuildStarted, DeploymentActors.Owner);
        return (build.Id, null);
    }

    public async Task<BuildVariablesView> ViewAsync(Deployment d, CancellationToken ct)
    {
        var source = await store.GetSourceAsync(d.DeploymentId, ct);
        var (state, message) = await StateAsync(d, source, ct);
        var plain = EnvironmentMeta.PlainNames(d.BuildEnvMetaJson);
        var names = source is null ? null : Names(source);
        HashSet<string> pushArgs = source is null ? [] : [.. protector.Names(source.ArgsJson)];
        var variables = Variables(d).OrderBy(v => v.Key, StringComparer.Ordinal)
            .Select(v => new BuildVariableView(v.Key, !plain.Contains(v.Key), plain.Contains(v.Key) ? v.Value : null,
                names is null ? null : (plain.Contains(v.Key) ? names.Args : names.Secrets).Contains(v.Key), pushArgs.Contains(v.Key))).ToList();
        var builds = (await store.RecentAsync(d.DeploymentId, 10, ct)).Select(View).ToList();
        return new(variables, EnvironmentApi.MaxVariables, new(state, message), d.BuildEnvPending, source is null ? null : new(source.SavedAt, source.SizeBytes), builds, Revision(d));
    }

    /// <summary>Names the variables as they are now, so that a push can say which ones it was built with. It is taken from the encrypted text: it says nothing about a value.</summary>
    public static string Revision(Deployment d) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(d.BuildEnvJson ?? "")))[..16];

    public static BuildView View(ImageBuild b) => new(b.Id, b.Status, b.Error, b.CreatedAt, b.StartedAt, b.FinishedAt);
}

/// <summary>Wakes the <see cref="BuildWorker"/>.</summary>
public sealed class BuildSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);
    public void Nudge() { try { _signal.Release(); } catch (SemaphoreFullException) { } }
    public Task WaitAsync(TimeSpan atMost, CancellationToken ct) => _signal.WaitAsync(atMost, ct);
}

/// <summary>
/// <c>/api/deploy/deployments/{id}/build-variables</c> (GET, POST), <c>/builds</c> (POST: build now), <c>/builds/{buildId}</c> (GET with the log, DELETE: cancel) and <c>/source</c> (PUT, DELETE).
/// </summary>
public static class BuildEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/deployments/{id}/build-variables", GetAsync);
        group.MapPost("/deployments/{id}/build-variables", ChangeAsync);
        group.MapPost("/deployments/{id}/builds", BuildAsync);
        group.MapGet("/deployments/{id}/builds/{buildId}", GetBuildAsync);
        group.MapDelete("/deployments/{id}/builds/{buildId}", CancelAsync);
        group.MapPut("/deployments/{id}/source", SaveSourceAsync);
        group.MapDelete("/deployments/{id}/source", RemoveSourceAsync);
    }

    private static async Task<(Deployment? Deployment, IResult? Refusal)> OwnAsync(string id, HttpContext http, IDeploymentRepository repo, CancellationToken ct, bool change = true)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (DeployEndpoints.IdentityOf(http) is not { } identity) return (null, Results.Unauthorized());
        if (change && !identity.EmailVerified)
            return (null, Results.Json(new ProblemDetails { Title = "Email not verified", Detail = "Please verify your email address before changing a deployment.", Status = 403 }, statusCode: 403));
        var deployment = await repo.GetAsync(id, ct);
        return deployment is null || deployment.UserId != identity.UserId || deployment.StoppedAt is not null ? (null, Results.NotFound()) : (deployment, null);
    }

    private static IResult Unreadable(ILogger logger, Exception ex, string id)
    {
        logger.LogError(ex, "The build variables of deployment {DeploymentId} cannot be protected or read.", id);
        return Results.Problem("The build variables could not be protected or read. Nothing was changed. This is a problem of the platform: try again later.", statusCode: 500, title: "Build variables unavailable");
    }

    private static async Task<IResult> GetAsync(string id, HttpContext http, IDeploymentRepository repo, BuildService service, ILogger<BuildService> logger, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnAsync(id, http, repo, ct, change: false);
        if (deployment is null) return refusal!;
        try { return Results.Ok(await service.ViewAsync(deployment, ct)); }
        catch (EnvironmentProtectionException ex) { return Unreadable(logger, ex, id); }
    }

    private static async Task<IResult> ChangeAsync(
        string id, EnvironmentChangeRequest body, HttpContext http, IDeploymentRepository repo, IBuildStore store, BuildService service, IEnvironmentProtector protector, CoreApiClient coreApi,
        DeploymentHistory history, ILogger<BuildService> logger, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnAsync(id, http, repo, ct);
        if (deployment is null) return refusal!;
        static IResult Invalid(IEnumerable<string> problems) =>
            Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [.. problems] }, title: "Invalid build variables", statusCode: 400);

        if (EnvironmentApi.Validate(body) is { Count: > 0 } problems) return Invalid(problems);
        var (entitlements, denied) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, deployment.UserId, "Your build variables were not changed.", logger, ct);
        if (entitlements is null) return denied!;

        try
        {
            var edit = EnvironmentEdit.Compute(service.Variables(deployment), deployment.BuildEnvMetaJson, body, "build variables");
            if (edit.Problems.Count > 0) return Invalid(edit.Problems);
            var plain = EnvironmentMeta.PlainNames(edit.NextMeta);
            var wrong = (body.Set ?? []).Select(i => BuildNames.Problem(i.Name, !plain.Contains(i.Name))).OfType<string>().ToList();
            if (wrong.Count > 0) return Invalid(wrong);
            if (!edit.Changed) return Results.Ok(new BuildVariablesChangeResponse(false, [], [], [], edit.NotFound, null, "Nothing changed, so nothing is built."));

            var json = edit.Next.Count == 0 ? null : protector.Protect(edit.Next);
            if (!await store.SaveVariablesAsync(id, deployment.BuildEnvJson, deployment.BuildEnvMetaJson, json, edit.NextMeta, ct))
                return Results.Problem("The build variables changed while you were editing them (another save finished first). Nothing was changed. Read them again and repeat your change.", statusCode: 409, title: "Build variables changed");
            await history.RecordAsync(deployment, DeploymentEventTypes.BuildVariablesChanged, DeploymentActors.Owner,
                $"{edit.Added.Count} added, {edit.Updated.Count + edit.NowPlain.Count + edit.NowSecret.Count} changed, {edit.Removed.Count} removed.");

            // Never an ordinary restart: the running container was built with the old values and would keep them.
            var (buildId, why) = await service.EnqueueAsync((await repo.GetAsync(id, CancellationToken.None))!, CancellationToken.None);
            return Results.Ok(new BuildVariablesChangeResponse(true, edit.Added, edit.Updated, edit.Removed, edit.NotFound, buildId,
                buildId is not null ? "Saved. A new image is being built with these variables and is deployed when it is ready; the running version keeps serving until then." : "Saved. " + why));
        }
        catch (EnvironmentProtectionException ex) { return Unreadable(logger, ex, id); }
    }

    private static async Task<IResult> BuildAsync(string id, HttpContext http, IDeploymentRepository repo, BuildService service, CoreApiClient coreApi, ILogger<BuildService> logger, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnAsync(id, http, repo, ct);
        if (deployment is null) return refusal!;
        var (entitlements, denied) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, deployment.UserId, "Nothing was built.", logger, ct);
        if (entitlements is null) return denied!;
        try
        {
            var (buildId, why) = await service.EnqueueAsync(deployment, ct);
            return buildId is null ? Results.Problem(why, statusCode: 409, title: "Not built") : Results.Json(new { buildId }, statusCode: 202);
        }
        catch (EnvironmentProtectionException ex) { return Unreadable(logger, ex, id); }
    }

    private static async Task<IResult> GetBuildAsync(string id, string buildId, HttpContext http, IDeploymentRepository repo, IBuildStore store, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnAsync(id, http, repo, ct, change: false);
        if (deployment is null) return refusal!;
        if (await store.GetBuildAsync(buildId, ct) is not { } build || build.DeploymentId != id) return Results.NotFound();
        return Results.Ok(new { build = BuildService.View(build), log = build.Log });
    }

    private static async Task<IResult> CancelAsync(string id, string buildId, HttpContext http, IDeploymentRepository repo, IBuildStore store, BuildSignal signal, TimeProvider time, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnAsync(id, http, repo, ct);
        if (deployment is null) return refusal!;
        if (await store.GetBuildAsync(buildId, ct) is not { } build || build.DeploymentId != id) return Results.NotFound();
        if (build.Status is BuildStatuses.Deploying) return Results.Problem("The new image is already being deployed.", statusCode: 409, title: "Too late to cancel");
        await store.FinishAsync(buildId, BuildStatuses.Canceled, "You cancelled it.", null, time.GetUtcNow(), ct);
        signal.Nudge();
        return Results.NoContent();
    }

    private static async Task<IResult> SaveSourceAsync(
        string id, HttpContext http, IDeploymentRepository repo, IBuildStore store, SourceArchive archive, IEnvironmentProtector protector, RegistryAlias alias, IOptions<DeployOptions> options,
        CoreApiClient coreApi, TimeProvider time, ILogger<BuildService> logger, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnAsync(id, http, repo, ct);
        if (deployment is null) return refusal!;
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = options.Value.MaxSourceBytes + 1024 * 1024;
        var (entitlements, denied) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, deployment.UserId, "The source was not saved.", logger, ct);
        if (entitlements is null) return denied!;

        string? file = null;
        try
        {
            (file, var size) = await archive.WriteAsync(id, http.Request.Body, ct);
            var (manifest, names) = await archive.InspectAsync(id, file, ct);
            var image = alias.ToInternal(manifest.Image);
            if (image != (await repo.GetAsync(id, ct))?.ImageRef)
                return Results.Problem("The deployment runs another image than the one this source was built into. The source was not saved.", statusCode: 409, title: "Source not saved");
            if (manifest.Args.Count > 0 && EnvironmentApi.Validate(new EnvironmentChangeRequest { Set = [.. manifest.Args.Select(a => new EnvironmentSetItem(a.Key, a.Value))] }).Count > 0
                || names.PushSecrets.Count > EnvironmentApi.MaxVariables || names.Args.Count + names.Secrets.Count > 1000)
                return Results.Problem("The build arguments of the source are not valid. The source was not saved.", statusCode: 400, title: "Source not saved");

            var old = await store.SaveSourceAsync(new SavedSource
            {
                DeploymentId = id, UserId = deployment.UserId, ImageRef = image, FileName = file, SizeBytes = size, ArgsJson = protector.Protect(manifest.Args),
                NamesJson = JsonSerializer.Serialize(names), SavedAt = time.GetUtcNow(),
            }, ct);
            file = null;
            if (old is not null) archive.Delete(old);
            logger.LogInformation("User {UserId} saved the source of deployment {DeploymentId} ({Size} bytes).", deployment.UserId, id, size);
            return Results.Ok(new { sizeBytes = size });
        }
        catch (SourceArchiveException ex) { return Results.Problem(ex.Message, statusCode: 400, title: "Source not saved"); }
        catch (EnvironmentProtectionException ex) { return Unreadable(logger, ex, id); }
        finally { if (file is not null) archive.Delete(file); }
    }

    private static async Task<IResult> RemoveSourceAsync(string id, HttpContext http, IDeploymentRepository repo, IBuildStore store, SourceArchive archive, CancellationToken ct)
    {
        var (deployment, refusal) = await OwnAsync(id, http, repo, ct);
        if (deployment is null) return refusal!;
        if (await store.RemoveSourceAsync(id, ct) is { } file) archive.Delete(file);
        return Results.NoContent();
    }
}
