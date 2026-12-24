using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Awid.Cli.Deploy;

/// <summary>
/// HTTP client for the Deploy API, accessed via the AWID Gateway at <c>/api/deploy/*</c>.
/// Requires an authenticated session (Bearer token) and X-Awid-Csrf header on mutations.
/// </summary>
/// <summary>What a delete request achieved: confirmed gone (204), or recorded and pending (202).</summary>
public enum DeleteOutcome { Deleted, Pending }

public sealed class DeployApiClient(HttpClient http)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<List<DeploymentDto>> ListAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync("/api/deploy/deployments", ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<List<DeploymentDto>>(JsonOptions, ct))!;
    }

    public async Task<DeploymentDto> CreateAsync(CreateDeploymentDto body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/deploy/deployments");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        request.Content = JsonContent.Create(body, options: JsonOptions);

        using var response = await http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);

        return (await response.Content.ReadFromJsonAsync<DeploymentDto>(JsonOptions, ct))!;
    }

    /// <summary>
    /// Updates an existing deployment in place (same ID, name and URL). Returns the deployment when the platform answered 200. A definite refusal (validation, not yours, being
    /// created or deleted, another update running, rate limited, the new version could not start and the previous one was restored) is a <see cref="DeployException"/> whose message says
    /// what to do. When there is NO usable answer - the connection failed, the request timed out, the Gateway timed out (504) or could not reach the Deploy API, or the platform said
    /// the update did not finish - it throws <see cref="UpdateOutcomeUnknownException"/>: the update may be running, may have finished or may have been rolled back, and the caller
    /// must find out (see <see cref="DeployCommand"/>) and must NOT send the same update again in the meantime. A cancelled <paramref name="ct"/> (Ctrl+C) is an OperationCanceledException.
    /// </summary>
    public async Task<DeploymentDto> UpdateAsync(string deploymentId, CreateDeploymentDto body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/deploy/deployments/{deploymentId}");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        request.Content = JsonContent.Create(body, options: JsonOptions);
        return await SendChangeAsync(request, ct);
    }

    /// <summary>
    /// Restarts a deployment: the platform replaces its container with a new one from the same configuration. The answers are those of <see cref="UpdateAsync"/> (a definite refusal is a
    /// <see cref="DeployException"/>; no usable answer is <see cref="UpdateOutcomeUnknownException"/>: the restart may be running, and it must NOT be sent again in the meantime).
    /// </summary>
    public async Task<DeploymentDto> RestartAsync(string deploymentId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/restart");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        return await SendChangeAsync(request, ct);
    }

    /// <summary>
    /// Stops a deployment WITHOUT deleting it (<c>POST .../stop</c>). Returns the deployment as it now is (200: stopped), or null with <paramref name="pending"/> when the platform recorded
    /// the stop but has not confirmed it yet (202: it completes by itself). A definite refusal is a <see cref="DeployException"/>; no usable answer is <see cref="UpdateOutcomeUnknownException"/>
    /// (stopping again is safe: a stop can be repeated). 404 and 405 mean the platform has no stop yet (an older version) or the deployment is not there: the caller looked it up first.
    /// </summary>
    public async Task<(DeploymentDto? Deployment, bool Pending)> StopAsync(string deploymentId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/stop");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, ct); }
        catch (HttpRequestException ex) { throw new UpdateOutcomeUnknownException($"The connection to the platform failed ({ex.Message})."); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new UpdateOutcomeUnknownException("The platform did not answer in time."); }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new LifecycleNotSupportedException();
            if (response.StatusCode == HttpStatusCode.Accepted) return (null, true);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                try { return (JsonSerializer.Deserialize<DeploymentDto>(text, JsonOptions) ?? throw new JsonException("empty"), false); }
                catch (JsonException) { throw new UpdateOutcomeUnknownException("The platform answered, but the answer could not be read."); }
            }
            if (UnknownOutcome(response.StatusCode, text) is { } reason) throw new UpdateOutcomeUnknownException(reason);
            await EnsureSuccessAsync(response, ct);
            throw new DeployException($"Server returned {(int)response.StatusCode}: {text}");
        }
    }

    /// <summary>
    /// Starts a STOPPED deployment from its saved configuration (<c>POST .../start</c>). The answers are those of <see cref="RestartAsync"/>: a definite refusal (not stopped, still stopping,
    /// stopped by an administrator, the start failed and it is still stopped) is a <see cref="DeployException"/> with the platform's words; no usable answer is
    /// <see cref="UpdateOutcomeUnknownException"/> and the start must NOT be sent again in the meantime.
    /// </summary>
    public async Task<DeploymentDto> StartAsync(string deploymentId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/start");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        return await SendChangeAsync(request, ct, notSupported: true);
    }

    /// <summary>
    /// The environment of a deployment: every variable's name and whether it is secret, and the VALUE of the plain ones only (the platform never returns a secret's value). Null: no such
    /// deployment, or this platform version has no environment API (see <see cref="EnvironmentNotSupportedException"/> for the latter).
    /// </summary>
    public async Task<EnvironmentDto?> GetEnvironmentAsync(string deploymentId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"/api/deploy/deployments/{deploymentId}/env", ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // 404 for a deployment that is not yours (or not there) and 404 for a platform without this API look alike; the deployment lookup that precedes this call tells them apart.
            return null;
        }

        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<EnvironmentDto>(JsonOptions, ct);
    }

    /// <summary>
    /// Changes the environment in ONE update: one restart for the whole change, health-checked, with the previous container and variables restored when it fails. The answers are those of
    /// <see cref="UpdateAsync"/>: a definite refusal is a <see cref="DeployException"/>; no usable answer is <see cref="UpdateOutcomeUnknownException"/> and the change must NOT be sent again in the meantime.
    /// </summary>
    public async Task<EnvironmentChangeResultDto> ChangeEnvironmentAsync(string deploymentId, EnvironmentChangeDto body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/env");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        request.Content = JsonContent.Create(body, options: JsonOptions);
        return await SendChangeAsync<EnvironmentChangeResultDto>(request, ct);
    }

    /// <summary>The build variables managed in the dashboard. Null: a platform without them (the deployment lookup before tells the two apart).</summary>
    public async Task<BuildVariableListDto?> GetBuildVariablesAsync(string deploymentId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"/api/deploy/deployments/{deploymentId}/build-variables", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<BuildVariableListDto>(JsonOptions, ct);
    }

    /// <summary>Saves the source of the image that runs, for automatic builds.</summary>
    public async Task SaveSourceAsync(string deploymentId, string archive, CancellationToken ct)
    {
        await using var file = File.OpenRead(archive);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/deploy/deployments/{deploymentId}/source") { Content = new StreamContent(file) };
        request.Content.Headers.ContentType = new("application/gzip");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new DeployException("this platform does not keep sources yet");
        await EnsureSuccessAsync(response, ct);
    }

    /// <summary>A deployment's custom domains and the account's allowance. Null: no such deployment of yours, or a platform without custom domains (the deployment lookup before tells them apart).</summary>
    public async Task<DomainListDto?> GetDomainsAsync(string deploymentId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"/api/deploy/deployments/{deploymentId}/domains", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<DomainListDto>(JsonOptions, ct);
    }

    /// <summary>Claims a host name for a deployment (201). A refusal (invalid name, plan limit, already in use) is a <see cref="DeployException"/> with the platform's words.</summary>
    public async Task<DomainDto> AddDomainAsync(string deploymentId, string hostname, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/domains") { Content = JsonContent.Create(new { hostname }, options: JsonOptions) };
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        using var response = await http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<DomainDto>(JsonOptions, ct))!;
    }

    /// <summary>Checks a domain's DNS on the platform now; returns the domain as it is after the check.</summary>
    public async Task<DomainDto> VerifyDomainAsync(string deploymentId, Guid domainId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/domains/{domainId}/verify");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        using var response = await http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<DomainDto>(JsonOptions, ct))!;
    }

    /// <summary>Suspends a domain (it stops being served; everything about it is kept) or resumes it (served again if the plan has room).</summary>
    public async Task<DomainDto> ChangeDomainAsync(string deploymentId, Guid domainId, string action, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/deploy/deployments/{deploymentId}/domains/{domainId}/{action}");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        using var response = await http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        return (await response.Content.ReadFromJsonAsync<DomainDto>(JsonOptions, ct))!;
    }

    /// <summary>Removes a domain; it stops being served at once.</summary>
    public async Task RemoveDomainAsync(string deploymentId, Guid domainId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/deploy/deployments/{deploymentId}/domains/{domainId}");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        using var response = await http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    /// <summary>
    /// What the account's plan allows per deployment, for checking a configuration before anything is built or sent. Null when the platform does not say (an older platform without
    /// the endpoint): the platform still refuses a configuration above the plan when it is sent.
    /// </summary>
    public async Task<DeployLimitsDto?> GetLimitsAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync("/api/deploy/limits", ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<DeployLimitsDto>(JsonOptions, ct);
    }

    /// <summary>The registry host and the caller's own image namespace, for <c>awid deploy init</c>. Null when the platform does not say (an older platform, or no registry configured).</summary>
    public async Task<RegistryInfoDto?> GetRegistryInfoAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync("/api/deploy/registry", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<RegistryInfoDto>(JsonOptions, ct);
    }

    /// <summary>What an update and a restart share: send it once, read a 200 as the deployment, turn a definite refusal into a <see cref="DeployException"/> and a missing answer into <see cref="UpdateOutcomeUnknownException"/>.</summary>
    private Task<DeploymentDto> SendChangeAsync(HttpRequestMessage request, CancellationToken ct, bool notSupported = false) => SendChangeAsync<DeploymentDto>(request, ct, notSupported);

    /// <param name="notSupported">A 404 or 405 means the platform has no such operation (an older version): <see cref="LifecycleNotSupportedException"/>.</param>
    private async Task<T> SendChangeAsync<T>(HttpRequestMessage request, CancellationToken ct, bool notSupported = false)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateOutcomeUnknownException($"The connection to the platform failed ({ex.Message}).");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateOutcomeUnknownException("The platform did not answer in time.");
        }

        using (response)
        {
            if (notSupported && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new LifecycleNotSupportedException();

            var text = await response.Content.ReadAsStringAsync(ct);

            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return JsonSerializer.Deserialize<T>(text, JsonOptions) ?? throw new JsonException("empty");
                }
                catch (JsonException)
                {
                    throw new UpdateOutcomeUnknownException("The platform answered, but the answer could not be read.");
                }
            }

            if (UnknownOutcome(response.StatusCode, text) is { } reason)
                throw new UpdateOutcomeUnknownException(reason);

            await EnsureSuccessAsync(response, ct);
            throw new DeployException($"Server returned {(int)response.StatusCode}: {text}");   // not reached: a non-success status always throws above
        }
    }

    /// <summary>
    /// Why a failed answer to an update says nothing certain about the update (null when it is a definite answer). The Gateway's own timeout (504) and unreachable-Deploy-API
    /// (503) answers carry <c>"outcome": "unknown"</c>; the Deploy API says "Update did not finish" when it could not even undo the update yet; a 5xx without any problem document
    /// did not come from the Deploy API at all (a proxy or a misconfiguration).
    /// </summary>
    private static string? UnknownOutcome(HttpStatusCode status, string body)
    {
        if (status == HttpStatusCode.GatewayTimeout) return "The platform timed out while applying the update.";
        var isProblemDocument = false;
        try
        {
            var problem = JsonSerializer.Deserialize<ProblemDto>(body, JsonOptions);
            isProblemDocument = problem is not null;
            if (string.Equals(problem?.Outcome, "unknown", StringComparison.Ordinal)) return problem?.Detail ?? "The platform could not confirm the update.";
            if (string.Equals(problem?.Title, UpdateDidNotFinishTitle, StringComparison.Ordinal)) return problem?.Detail ?? "The update did not finish.";
        }
        catch (JsonException) { /* not a problem document */ }

        // A 5xx that is NOT a problem document did not come from the Deploy API: a proxy or CDN answered (an empty body, or an HTML error page such as Cloudflare's 524 when the update outlived
        // its 125-second wait, or 502/503/522/523 when it could not reach the origin). The Deploy API may have begun the update, so nothing is known.
        // 520-527 are Cloudflare's own origin errors (the Deploy API never answers them): whatever the body says, they are not an answer about the update.
        return (int)status is >= 520 and <= 527 || ((int)status >= 500 && !isProblemDocument) ? $"The platform answered {(int)status} without saying what happened." : null;
    }

    /// <summary>The title of the Deploy API's answer when an update could not be finished or undone yet (<c>DeployEndpoints</c>): the deployment is still marked as updating.</summary>
    internal const string UpdateDidNotFinishTitle = "Update did not finish";

    /// <summary>
    /// The deployment of this name among <paramref name="deployments"/>: exactly one, none, or several. A name is unique among a user's active deployments, so several means something is
    /// wrong, and the caller must stop rather than pick one (or create another).
    /// </summary>
    public static (DeploymentDto? Single, IReadOnlyList<DeploymentDto> All) FindByName(IEnumerable<DeploymentDto> deployments, string name)
    {
        var matches = deployments.Where(d => string.Equals(d.Name, name, StringComparison.Ordinal)).ToList();
        return (matches.Count == 1 ? matches[0] : null, matches);
    }

    public async Task<DeploymentDto?> GetAsync(string deploymentId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"/api/deploy/deployments/{deploymentId}", ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        await EnsureSuccessAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<DeploymentDto>(JsonOptions, ct);
    }

    /// <summary>
    /// Deletes a deployment. <see cref="DeleteOutcome.Deleted"/> only for HTTP 204: the Runtime Manager confirmed the teardown.
    /// HTTP 202 is <see cref="DeleteOutcome.Pending"/>: the delete is recorded and will be completed, but it is NOT done yet.
    /// Any other success status is unexpected and never reported as "deleted".
    /// </summary>
    public async Task<DeleteOutcome> DeleteAsync(string deploymentId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/deploy/deployments/{deploymentId}");
        request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");

        using var response = await http.SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new DeployException($"Deployment '{deploymentId}' not found.");

        await EnsureSuccessAsync(response, ct);

        return response.StatusCode switch
        {
            HttpStatusCode.NoContent => DeleteOutcome.Deleted,
            HttpStatusCode.Accepted => DeleteOutcome.Pending,
            _ => throw new DeployException($"Unexpected response {(int)response.StatusCode} to the delete request; run 'awid deploy status {deploymentId}' to see whether it is gone."),
        };
    }

    /// <summary>
    /// Streams log lines from a deployment. Each yielded string is one line (without trailing newline).
    /// The server streams the response as plain text; the method reads until the connection closes or
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    public async IAsyncEnumerable<string> StreamLogsAsync(
        string deploymentId,
        int tail,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/deploy/deployments/{deploymentId}/logs?tail={tail}");

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new DeployException($"Deployment '{deploymentId}' not found.");

        await EnsureSuccessAsync(response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new System.IO.StreamReader(stream);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) yield break;
            yield return line;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        // A token the server does not accept says nothing useful by itself; tell the user what to do.
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new DeployException("Not authenticated: the token is missing, invalid, expired or revoked. Run 'awid login' to sign in again.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new DeployException("Too many requests. Wait a minute and try again.");

        var body = await response.Content.ReadAsStringAsync(ct);

        // Above the plan: what was asked and what the plan allows, in the same words as the CLI's own check.
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity && PlanLimitCheck.FromProblem(body) is { } overPlan)
            throw new PlanLimitExceededException(overPlan);

        // Try to extract a problem details message
        try
        {
            var problem = JsonSerializer.Deserialize<ProblemDto>(body, JsonOptions);

            // Surface actionable guidance for known error codes.
            if (problem?.Extensions?.Code == "EMAIL_NOT_VERIFIED")
                throw new DeployException(
                    "Your email address is not verified. Check your inbox for a verification email, " +
                    "or run 'awid resend-verification' to get a new one.");

            // A validation problem (HTTP 400) lists what is wrong in "errors"; say it, the title alone does not help.
            if (problem?.Errors is { Count: > 0 } errors)
                throw new DeployException($"({(int)response.StatusCode}) {problem.Title ?? "Invalid request"}: " + string.Join(" ", errors.Values.SelectMany(v => v)));

            if (problem?.Detail is { Length: > 0 })
                throw new DeployException($"({(int)response.StatusCode}) {problem.Detail}");
            if (problem?.Title is { Length: > 0 })
                throw new DeployException($"({(int)response.StatusCode}) {problem.Title}");
        }
        catch (JsonException) { /* fall through to generic error */ }
        catch (DeployException) { throw; }

        throw new DeployException($"Server returned {(int)response.StatusCode}: {body}");
    }

    private sealed record ProblemExtensions([property: JsonPropertyName("code")] string? Code);

    private sealed record ProblemDto(
        string? Title,
        string? Detail,
        [property: JsonPropertyName("extensions")] ProblemExtensions? Extensions,
        [property: JsonPropertyName("errors")] Dictionary<string, string[]>? Errors = null,
        [property: JsonPropertyName("outcome")] string? Outcome = null);
}

public class DeployException(string message) : Exception(message);

/// <summary>The platform answered 404/405 to a stop or a start: it predates them (or the deployment is gone; the command looked it up just before).</summary>
public sealed class LifecycleNotSupportedException() : Exception("This AWID platform does not support stopping and starting deployments yet.");

/// <summary>The platform gave no usable answer to an update: it may be running, may have been applied or may have been rolled back. See <see cref="DeployApiClient.UpdateAsync"/>.</summary>
public sealed class UpdateOutcomeUnknownException(string reason) : Exception(reason);

// ---- DTO types -----------------------------------------------------------------------

public sealed record CreateDeploymentDto
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("imageRef")]
    public required string ImageRef { get; init; }

    [JsonPropertyName("port")]
    public int Port { get; init; } = 8080;

    [JsonPropertyName("memoryMb")]
    public int MemoryMb { get; init; } = 256;

    [JsonPropertyName("cpuCores")]
    public double CpuCores { get; init; } = 0.25;

    [JsonPropertyName("diskMb")]
    public int DiskMb { get; init; } = 512;

    [JsonPropertyName("healthCheckPath")]
    public string HealthCheckPath { get; init; } = "/health";

    /// <summary>
    /// The environment variables. NULL is left out of the request: on an update the deployment then keeps the variables it has (on a creation there are none). An object, including an
    /// empty one, is the deployment's complete set and replaces what it has.
    /// </summary>
    [JsonPropertyName("envVars")]
    public Dictionary<string, string>? EnvVars { get; init; }

    /// <summary>The NAMES of the build-time variables of this image, for the dashboard. NEVER values: not of build arguments, and certainly not of build secrets.</summary>
    [JsonPropertyName("buildVariables")]
    public BuildVariablesDto? BuildVariables { get; init; }

    /// <summary>Which state of the dashboard's build variables this image was built with. Null is left out: none were read.</summary>
    [JsonPropertyName("buildVariablesRevision")]
    public string? BuildVariablesRevision { get; init; }
}

/// <summary>The dashboard's build variables. A secret one has no value here: it is never sent back.</summary>
public sealed record BuildVariableListDto
{
    [JsonPropertyName("variables")] public List<BuildVariableDto> Variables { get; init; } = [];
    [JsonPropertyName("revision")] public string? Revision { get; init; }
    [JsonPropertyName("source")] public SavedSourceDto? Source { get; init; }
}

public sealed record BuildVariableDto(
    [property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("secret")] bool Secret, [property: JsonPropertyName("value")] string? Value);

public sealed record SavedSourceDto([property: JsonPropertyName("savedAt")] DateTimeOffset SavedAt, [property: JsonPropertyName("sizeBytes")] long SizeBytes);

public sealed record BuildVariablesDto
{
    [JsonPropertyName("args")] public List<string> Args { get; init; } = [];
    [JsonPropertyName("secrets")] public List<string> Secrets { get; init; } = [];
}

public sealed record DeploymentDto
{
    [JsonPropertyName("deploymentId")]
    public required string DeploymentId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("publicUrl")]
    public required string PublicUrl { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the last in-place update completed (null: never updated). It moves only when an update succeeds, which is how an update whose answer was lost is confirmed.</summary>
    [JsonPropertyName("updatedAt")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonPropertyName("restartCount")]
    public int? RestartCount { get; init; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; init; }

    /// <summary>The names (never the values) of the deployment's environment variables; null when the platform could not read them.</summary>
    [JsonPropertyName("envVarNames")]
    public string[]? EnvVarNames { get; init; }

    [JsonPropertyName("buildVariables")]
    public BuildVariablesDto? BuildVariables { get; init; }

    /// <summary>Set while the deployment is stopped (it still exists; 'awid deploy start' runs it again). Absent from older platforms.</summary>
    [JsonPropertyName("stoppedSince")]
    public DateTimeOffset? StoppedSince { get; init; }

    /// <summary>"owner" or "admin": who stopped it. An owner cannot start what an administrator stopped.</summary>
    [JsonPropertyName("stoppedBy")]
    public string? StoppedBy { get; init; }
}

public sealed record EnvironmentVariableDto
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("secret")] public bool Secret { get; init; } = true;

    /// <summary>Only for a plain variable. A secret's value is never returned.</summary>
    [JsonPropertyName("value")] public string? Value { get; init; }
}

/// <summary>One DNS record to create for a custom domain.</summary>
public sealed record DnsRecordDto(
    [property: JsonPropertyName("purpose")] string Purpose,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("note")] string? Note);

/// <summary>A custom domain as the platform reports it (see the Deploy API's DomainView).</summary>
public sealed record DomainDto
{
    [JsonPropertyName("id")] public Guid Id { get; init; }
    [JsonPropertyName("hostname")] public required string Hostname { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
    [JsonPropertyName("apex")] public bool? Apex { get; init; }
    [JsonPropertyName("problem")] public string? Problem { get; init; }
    [JsonPropertyName("suspension")] public string? Suspension { get; init; }
    [JsonPropertyName("suspensionDetail")] public string? SuspensionDetail { get; init; }
    [JsonPropertyName("certificateStatus")] public string CertificateStatus { get; init; } = "none";
    [JsonPropertyName("certificateDetail")] public string? CertificateDetail { get; init; }
    [JsonPropertyName("httpsReady")] public bool HttpsReady { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
    [JsonPropertyName("records")] public List<DnsRecordDto> Records { get; init; } = [];
}

/// <summary>A deployment's custom domains and the account's allowance.</summary>
public sealed record DomainListDto
{
    [JsonPropertyName("available")] public bool Available { get; init; }
    [JsonPropertyName("used")] public int Used { get; init; }
    [JsonPropertyName("max")] public int? Max { get; init; }
    [JsonPropertyName("domains")] public List<DomainDto> Domains { get; init; } = [];
}

public sealed record EnvironmentDto
{
    [JsonPropertyName("variables")] public List<EnvironmentVariableDto> Variables { get; init; } = [];
    [JsonPropertyName("max")] public int Max { get; init; }
    [JsonPropertyName("deploymentName")] public string? DeploymentName { get; init; }
}

public sealed record EnvironmentSetDto
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("value")] public string? Value { get; init; }
    [JsonPropertyName("secret")] public bool? Secret { get; init; }
}

public sealed record EnvironmentChangeDto
{
    [JsonPropertyName("set")] public List<EnvironmentSetDto>? Set { get; init; }
    [JsonPropertyName("remove")] public List<string>? Remove { get; init; }
}

public sealed record EnvironmentChangeResultDto
{
    [JsonPropertyName("changed")] public bool Changed { get; init; }
    [JsonPropertyName("added")] public List<string> Added { get; init; } = [];
    [JsonPropertyName("updated")] public List<string> Updated { get; init; } = [];
    [JsonPropertyName("removed")] public List<string> Removed { get; init; } = [];
    [JsonPropertyName("notFound")] public List<string> NotFound { get; init; } = [];
    [JsonPropertyName("nowPlain")] public List<string> NowPlain { get; init; } = [];
    [JsonPropertyName("nowSecret")] public List<string> NowSecret { get; init; } = [];
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}

public sealed record RegistryInfoDto
{
    [JsonPropertyName("registry")] public string? Registry { get; init; }
    [JsonPropertyName("userId")] public string? UserId { get; init; }
    [JsonPropertyName("imagePrefix")] public string? ImagePrefix { get; init; }
}
