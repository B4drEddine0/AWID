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
        [property: JsonPropertyName("errors")] Dictionary<string, string[]>? Errors = null);
}

public sealed class DeployException(string message) : Exception(message);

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

    [JsonPropertyName("envVars")]
    public Dictionary<string, string> EnvVars { get; init; } = new();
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

    [JsonPropertyName("restartCount")]
    public int? RestartCount { get; init; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; init; }
}
