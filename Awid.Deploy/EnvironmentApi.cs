using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.Deploy.Data;
using Awid.Runtime;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// Which variables of a deployment are plain (stored as <see cref="Deployment.EnvMetaJson"/>). The format is <c>{"plain":["A","B"]}</c>: names only. EVERYTHING ELSE IS SECRET: a missing,
/// null, damaged or unrecognised value means "no plain variables", never "all plain", so that no failure of this class can show a secret.
/// </summary>
public static class EnvironmentMeta
{
    public static HashSet<string> PlainNames(string? json)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("plain", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name) result.Add(name);
        }
        catch (JsonException) { /* damaged: no plain variables */ }
        return result;
    }

    /// <summary>The stored form; null when no variable is plain (the common case stays a null column).</summary>
    public static string? Serialize(IEnumerable<string> plainNames)
    {
        var sorted = plainNames.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return sorted.Length == 0 ? null : JsonSerializer.Serialize(new { plain = sorted });
    }
}

/// <summary>One variable in the request to change an environment.</summary>
/// <param name="Name">The variable name.</param>
/// <param name="Value">The new value. Required for a new variable, for a change of value, and when a secret is made plain. Omitted: the value stays (only the flag may change).</param>
/// <param name="Secret">True: secret. False: plain (its value is shown to its owner). Omitted: an existing variable keeps its flag; a new one is secret.</param>
public sealed record EnvironmentSetItem(string Name, string? Value = null, bool? Secret = null);

public sealed record EnvironmentChangeRequest
{
    public IReadOnlyList<EnvironmentSetItem>? Set { get; init; }
    public IReadOnlyList<string>? Remove { get; init; }
}

public sealed record EnvironmentVariableView(string Name, bool Secret, string? Value);

public sealed record EnvironmentView(IReadOnlyList<EnvironmentVariableView> Variables, int Max, string DeploymentName);

public sealed record EnvironmentChangeResponse(bool Changed, IReadOnlyList<string> Added, IReadOnlyList<string> Updated, IReadOnlyList<string> Removed, IReadOnlyList<string> NotFound,
    IReadOnlyList<string> NowPlain, IReadOnlyList<string> NowSecret, string Status, string? Message);

/// <summary>
/// <c>GET</c> and <c>POST /api/deploy/deployments/{id}/env</c>: the environment of ONE deployment of the caller (anyone else's is a 404). Values of SECRET variables are never returned
/// by anything; the values of plain variables are (they are what the owner chose to be able to see). A change is ONE update through <see cref="DeploymentUpdater"/>: a single recorded
/// transition, a single replacement of the container (the new one is health-checked, and on failure the previous container AND its previous environment come back), however many variables the
/// request changes.
/// </summary>
public static partial class EnvironmentApi
{
    public const int MaxVariables = 128;
    public const int MaxValueLength = 16 * 1024;
    public const int MaxTotalBytes = 256 * 1024;

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z")]
    private static partial Regex NamePattern();

    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/deployments/{id}/env", GetAsync);
        group.MapPost("/deployments/{id}/env", ChangeAsync);
    }

    /// <summary>The problems with a request, empty when it is acceptable. Names and values are never echoed back in a message (a value may be a secret; a name may be a paste of one).</summary>
    public static IReadOnlyList<string> Validate(EnvironmentChangeRequest request)
    {
        var problems = new List<string>();
        var set = request.Set ?? [];
        var remove = request.Remove ?? [];
        if (set.Count == 0 && remove.Count == 0) problems.Add("Nothing to change: give at least one variable to set or remove.");
        if (set.Count + remove.Count > MaxVariables * 2) problems.Add("Too many variables in one request.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < set.Count; i++)
        {
            var item = set[i];
            if (item is null || item.Name is null || !NamePattern().IsMatch(item.Name)) { problems.Add($"Variable {i + 1} to set has an invalid name (letters, digits and '_', not starting with a digit, at most 255 characters)."); continue; }
            if (!seen.Add(item.Name)) problems.Add($"Variable {i + 1} to set repeats a name that appears earlier in the request.");
            if (item.Value is not null)
            {
                if (item.Value.Length > MaxValueLength) problems.Add($"The value of variable {i + 1} is longer than {MaxValueLength} characters.");
                if (item.Value.Contains('\0')) problems.Add($"The value of variable {i + 1} contains a NUL character, which an environment variable cannot hold.");
            }
        }

        var removing = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < remove.Count; i++)
        {
            var name = remove[i];
            if (name is null || !NamePattern().IsMatch(name)) { problems.Add($"Variable {i + 1} to remove has an invalid name."); continue; }
            removing.Add(name);
            if (seen.Contains(name)) problems.Add($"Variable {i + 1} to remove is also in the list to set.");
        }

        return problems;
    }

    // ---- GET -------------------------------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> GetAsync(string id, HttpContext http, IDeploymentRepository repo, IEnvironmentProtector protector, ILogger<EnvironmentChangeRequest> logger, CancellationToken ct)
    {
        var identity = DeployEndpoints.IdentityOf(http);
        if (identity is null) return Results.Unauthorized();

        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId || deployment.StoppedAt is not null) return Results.NotFound();

        Dictionary<string, string> environment;
        try { environment = protector.Unprotect(deployment.EnvVarsJson); }
        catch (EnvironmentProtectionException ex)
        {
            logger.LogError(ex, "The environment of deployment {DeploymentId} cannot be read.", id);
            return Results.Problem("The environment variables could not be read. This is a problem of the platform: try again later.", statusCode: 500, title: "Environment unavailable");
        }

        var plain = EnvironmentMeta.PlainNames(deployment.EnvMetaJson);
        var variables = environment.Keys.Order(StringComparer.Ordinal)
            .Select(name => plain.Contains(name) ? new EnvironmentVariableView(name, false, environment[name]) : new EnvironmentVariableView(name, true, null))
            .ToList();

        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new EnvironmentView(variables, MaxVariables, deployment.Name));
    }

    // ---- POST ------------------------------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ChangeAsync(
        string id,
        EnvironmentChangeRequest body,
        HttpContext http,
        CoreApiClient coreApi,
        IRuntimeClient runtime,
        IDeploymentRepository repo,
        DeploymentUpdater updater,
        IEnvironmentProtector protector,
        IHostApplicationLifetime lifetime,
        ILogger<EnvironmentChangeRequest> logger,
        CancellationToken ct)
    {
        var identity = DeployEndpoints.IdentityOf(http);
        if (identity is null) return Results.Unauthorized();
        if (!identity.EmailVerified)
            return Results.Json(new ProblemDetails { Title = "Email not verified", Detail = "Please verify your email address before changing a deployment.", Status = 403 }, statusCode: 403);

        var problems = Validate(body);
        if (problems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [.. problems] }, title: "Invalid environment change", statusCode: 400);

        // Somebody else's deployment is indistinguishable from none.
        var deployment = await repo.GetAsync(id, ct);
        if (deployment is null || deployment.UserId != identity.UserId) return Results.NotFound();
        var expectedEnvironment = deployment.EnvVarsJson;   // what the change is computed from: the repository compares it with the row under its lock
        var expectedMeta = deployment.EnvMetaJson;

        var (entitlements, refusal) = await DeployEndpoints.LookupEntitlementsAsync(coreApi, identity.UserId, "Your deployment was not changed.", logger, ct);
        if (entitlements is null) return refusal!;

        // Saving the environment restarts the deployment with its SAVED resources: they must fit the plan the owner has now. Refused before anything is stored or restarted.
        if (PlanLimits.SavedRefusal(deployment, entitlements, "restarted with the new environment (nothing was saved)") is { } overPlan) return overPlan;

        // The new environment is computed from the one read now and proven protectable BEFORE anything is recorded; the repository then checks, under its lock, that the deployment's environment is
        // still the one this was computed from.
        Dictionary<string, string> current;
        try { current = protector.Unprotect(expectedEnvironment); }
        catch (EnvironmentProtectionException ex)
        {
            logger.LogError(ex, "The environment of deployment {DeploymentId} cannot be read; the change was not begun.", id);
            return Results.Problem("The environment variables could not be opened, so the change was not carried out. Your deployment was not changed. This is a problem of the platform: try again later.", statusCode: 500, title: "Environment unavailable");
        }

        var edit = EnvironmentEdit.Compute(current, expectedMeta, body, "environment variables");
        if (edit.Problems.Count > 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [.. edit.Problems] }, title: "Invalid environment change", statusCode: 400);   // names only, never values
        if (!edit.Changed)
        {
            return Results.Ok(new EnvironmentChangeResponse(false, [], [], [], [.. edit.NotFound], [], [], deployment.Status, "Nothing changed: the environment already is what you asked for, so the deployment was not restarted."));
        }
        var (next, nextPlainStored) = (edit.Next, edit.NextMeta);
        var (added, updated, removed, notFound, nowPlain, nowSecret) = (edit.Added, edit.Updated, edit.Removed, edit.NotFound, edit.NowPlain, edit.NowSecret);

        string storedNext;
        try { storedNext = protector.Protect(next); }
        catch (EnvironmentProtectionException ex)
        {
            logger.LogError(ex, "The new environment of deployment {DeploymentId} could not be protected; the change was not begun.", id);
            return Results.Problem("The environment variables could not be protected, so nothing was stored or changed. Your deployment was not changed. This is a problem of the platform: try again later.", statusCode: 500, title: "Environment unavailable");
        }

        if (!await runtime.IsAvailableAsync(ct))
            return Results.Json(new ProblemDetails { Title = "Runtime Manager unavailable", Detail = "The deployment runtime is temporarily unavailable. Please try again. Your deployment was not changed.", Status = 503 }, statusCode: 503);

        ct.ThrowIfCancellationRequested();   // the last point at which the caller can still say no

        var outcome = await updater.UpdateAsync(identity.UserId, id, deployment.Name, next: null, lifetime.ApplicationStopping, keepEnvironment: false,
            environment: new EnvironmentChange(expectedEnvironment, expectedMeta, storedNext, nextPlainStored));

        if (outcome.Kind == UpdateKind.Refused && outcome.Begin == UpdateBeginOutcome.EnvironmentChanged)
            return Results.Problem("The environment changed while you were editing it (another save finished first). Nothing was changed. Read it again and repeat your change.", statusCode: 409, title: "Environment changed");

        await DeployEndpoints.RecordOutcomeAsync(http.RequestServices.GetRequiredService<DeploymentHistory>(), deployment, outcome, "environment", DeploymentActors.Owner);
        if (outcome.Kind != UpdateKind.Updated)
            return await DeployEndpoints.OutcomeResultAsync(outcome, id, deployment, identity.UserId, repo, protector, logger, "update");

        logger.LogInformation("User {UserId} changed the environment of deployment {DeploymentId} ({Name}): {Added} added, {Updated} updated, {Removed} removed.",
            identity.UserId, id, deployment.Name, added.Count, updated.Count, removed.Count);   // counts only: never a name or a value
        return Results.Ok(new EnvironmentChangeResponse(true, [.. added], [.. updated], [.. removed], [.. notFound], [.. nowPlain], [.. nowSecret], "starting",
            "The deployment was restarted once with the new environment; the new version is health-checked and the previous one is restored if it does not become healthy."));
    }
}

/// <summary>What a request makes of a set of variables: the same rules for the runtime environment and the build variables.</summary>
public sealed record EnvironmentEdit(
    Dictionary<string, string> Next, string? NextMeta, bool Changed, IReadOnlyList<string> Problems,
    List<string> Added, List<string> Updated, List<string> Removed, List<string> NotFound, List<string> NowPlain, List<string> NowSecret)
{
    public static EnvironmentEdit Compute(Dictionary<string, string> current, string? currentMeta, EnvironmentChangeRequest body, string what)
    {
        var plain = EnvironmentMeta.PlainNames(currentMeta);
        var next = new Dictionary<string, string>(current, StringComparer.Ordinal);
        var nextPlain = new HashSet<string>(plain, StringComparer.Ordinal);
        var added = new List<string>(); var updated = new List<string>(); var removed = new List<string>(); var notFound = new List<string>();
        var nowPlain = new List<string>(); var nowSecret = new List<string>();
        var invalid = new List<string>();

        foreach (var item in body.Set ?? [])
        {
            var exists = current.ContainsKey(item.Name);
            var wasPlain = plain.Contains(item.Name);
            var wantPlain = item.Secret is { } secret ? !secret : exists && wasPlain;   // a new variable with no flag is SECRET; an existing one keeps its own

            // A secret becomes visible only together with a value the caller supplies now: nobody learns an existing secret by flipping its flag.
            if (exists && !wasPlain && wantPlain && item.Value is null) { invalid.Add($"'{item.Name}' is secret. To make it plain, give its value again; its stored value is never shown."); continue; }
            if (!exists && item.Value is null) { invalid.Add($"'{item.Name}' does not exist yet: give a value for it."); continue; }

            var changedValue = item.Value is not null && (!exists || !string.Equals(current[item.Name], item.Value, StringComparison.Ordinal));
            if (item.Value is not null) next[item.Name] = item.Value;
            if (wantPlain) nextPlain.Add(item.Name); else nextPlain.Remove(item.Name);

            if (!exists) added.Add(item.Name);
            else if (changedValue) updated.Add(item.Name);
            if (exists && wasPlain != wantPlain) (wantPlain ? nowPlain : nowSecret).Add(item.Name);
        }

        foreach (var name in body.Remove ?? [])
        {
            if (next.Remove(name)) { removed.Add(name); nextPlain.Remove(name); }
            else notFound.Add(name);
        }

        if (invalid.Count == 0)
        {
            if (next.Count > EnvironmentApi.MaxVariables) invalid.Add($"At most {EnvironmentApi.MaxVariables} {what} are allowed; this change would leave {next.Count}.");
            if (next.Sum(kv => (long)kv.Key.Length + kv.Value.Length + 1) > EnvironmentApi.MaxTotalBytes) invalid.Add($"The {what} would be larger than {EnvironmentApi.MaxTotalBytes / 1024} KB.");
        }

        var meta = EnvironmentMeta.Serialize(nextPlain.Where(next.ContainsKey));
        var same = current.Count == next.Count && current.All(kv => next.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal))
            && string.Equals(EnvironmentMeta.Serialize(plain.Where(current.ContainsKey)), meta, StringComparison.Ordinal);
        return new(next, meta, !same, invalid, added, updated, removed, notFound, nowPlain, nowSecret);
    }
}

/// <summary>The build-time variable NAMES of a deployment (stored as <see cref="Deployment.BuildVarsJson"/>). Names only: values are never sent to the platform, by any CLI version.</summary>
public sealed record BuildVariablesDto(IReadOnlyList<string>? Args = null, IReadOnlyList<string>? Secrets = null);

public static partial class BuildVariableMeta
{
    public const int MaxNames = 128;

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,254}\z")]
    private static partial System.Text.RegularExpressions.Regex NamePattern();

    /// <summary>Problems with a reported list (empty when acceptable). Never echoes a name back: a client that mistakenly put a value there must not see it repeated.</summary>
    public static IReadOnlyList<string> Validate(BuildVariablesDto? dto)
    {
        if (dto is null) return [];
        var problems = new List<string>();
        var args = dto.Args ?? [];
        var secrets = dto.Secrets ?? [];
        if (args.Count > MaxNames || secrets.Count > MaxNames) problems.Add($"At most {MaxNames} build-time variable names of each kind are accepted.");
        if (args.Concat(secrets).Any(n => n is null || !NamePattern().IsMatch(n))) problems.Add("A build-time variable name is not valid (letters, digits and '_', not starting with a digit).");
        if (args.Distinct(StringComparer.Ordinal).Count() != args.Count || secrets.Distinct(StringComparer.Ordinal).Count() != secrets.Count) problems.Add("A build-time variable name is listed twice.");
        if (args.Intersect(secrets, StringComparer.Ordinal).Any()) problems.Add("A name cannot be both a build argument and a build secret.");
        return problems;
    }

    /// <summary>The stored form, names sorted; null when nothing was reported.</summary>
    public static string? Serialize(BuildVariablesDto? dto) => dto is null ? null
        : JsonSerializer.Serialize(new { args = (dto.Args ?? []).Order(StringComparer.Ordinal).ToArray(), secrets = (dto.Secrets ?? []).Order(StringComparer.Ordinal).ToArray() });

    /// <summary>What is stored, for the response; null when nothing was reported or the text is damaged (never a guess).</summary>
    public static BuildVariablesDto? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            IReadOnlyList<string> Read(string property) => document.RootElement.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array
                ? [.. list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!)] : [];
            return new BuildVariablesDto(Read("args"), Read("secrets"));
        }
        catch (JsonException) { return null; }
    }
}
