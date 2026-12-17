using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Awid.Runtime;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>
/// HTTP client for the Runtime Manager Unix socket API (<c>/run/awid-runtime/awid-runtime.sock</c>).
/// Translates Deploy API calls into Runtime Manager requests.
///
/// Every failure to get an answer (the socket is gone, the connection resets, the request times out) is a <see cref="RuntimeException"/>, so callers have ONE
/// failure to handle and a deletion can never be mistaken for "answered". Each request has its own timeout (a start, which includes the image pull,
/// gets <see cref="DeployOptions.RuntimeStartTimeout"/>); the shared HttpClient has none.
/// </summary>
public sealed class RuntimeClient(IHttpClientFactory httpClientFactory, IOptions<DeployOptions> options, ILogger<RuntimeClient> logger) : IRuntimeClient, IImageBuildClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Starts a new container. Returns the public URL and the applied limits on success.</summary>
    public async Task<StartResponse> StartAsync(StartRequest request, CancellationToken ct)
    {
        using var response = await SendAsync("start", options.Value.RuntimeStartTimeout, ct,
            (client, token) => client.PostAsJsonAsync("http://runtime/deployments", request, JsonOptions, token));

        if (!response.IsSuccessStatusCode)
            throw await FailureAsync("start", response, ct);

        return (await response.Content.ReadFromJsonAsync<StartResponse>(JsonOptions, ct))!;
    }

    /// <summary>Replaces the container of a deployment (see <see cref="IRuntimeClient.ReplaceAsync"/>). Gets the same timeout as a start: it includes the image pull.</summary>
    public async Task<StartResponse> ReplaceAsync(StartRequest request, CancellationToken ct)
    {
        using var response = await SendAsync("replace", options.Value.RuntimeStartTimeout, ct,
            (client, token) => client.PutAsJsonAsync($"http://runtime/deployments/{request.DeploymentId}", request, JsonOptions, token));

        if (!response.IsSuccessStatusCode)
            throw await FailureAsync("replace", response, ct);

        return (await response.Content.ReadFromJsonAsync<StartResponse>(JsonOptions, ct))!;
    }

    /// <summary>Returns the current status of a deployment, or null if not found.</summary>
    public async Task<ContainerStatusResponse?> GetStatusAsync(string deploymentId, CancellationToken ct)
    {
        using var response = await SendAsync("status", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.GetAsync($"http://runtime/deployments/{deploymentId}", token));

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode) throw await FailureAsync("status", response, ct);
        return await response.Content.ReadFromJsonAsync<ContainerStatusResponse>(JsonOptions, ct);
    }

    public async Task<RuntimeDiagnosticsResponse> GetDiagnosticsAsync(CancellationToken ct)
    {
        using var response = await SendAsync("diagnostics", options.Value.RuntimeRequestTimeout, ct, (client, token) => client.GetAsync("http://runtime/diagnostics", token));
        if (!response.IsSuccessStatusCode) throw await FailureAsync("diagnostics", response, ct);
        return (await response.Content.ReadFromJsonAsync<RuntimeDiagnosticsResponse>(JsonOptions, ct))!;
    }

    /// <summary>Stops a deployment without deleting it (see <see cref="IRuntimeClient.SuspendAsync"/>). Only 204 is a confirmation.</summary>
    public async Task SuspendAsync(string deploymentId, CancellationToken ct)
    {
        using var response = await SendAsync("suspend", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.PostAsync($"http://runtime/deployments/{deploymentId}/stop", null, token));

        if (!response.IsSuccessStatusCode) throw await FailureAsync("suspend", response, ct);
    }

    /// <summary>
    /// Stops and removes a deployment. Returns normally only when the Runtime Manager CONFIRMED the teardown: 204, or 404 (nothing left).
    /// Anything else, including no answer at all, is a <see cref="RuntimeException"/>.
    /// </summary>
    public async Task StopAsync(string deploymentId, CancellationToken ct)
    {
        using var response = await SendAsync("stop", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.DeleteAsync($"http://runtime/deployments/{deploymentId}", token));

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogDebug("Runtime Manager: deployment {DeploymentId} not found on stop (already gone)", deploymentId);
            return;
        }

        if (!response.IsSuccessStatusCode) throw await FailureAsync("stop", response, ct);
    }

    /// <summary>
    /// Fetches the last <paramref name="tail"/> log lines for a deployment.
    /// Returns null if the deployment is not found.
    /// </summary>
    public async Task<string?> GetLogsAsync(string deploymentId, int tail, CancellationToken ct)
    {
        using var response = await SendAsync("logs", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.GetAsync($"http://runtime/deployments/{deploymentId}/logs?tail={tail}", token));

        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        if (!response.IsSuccessStatusCode) throw await FailureAsync("logs", response, ct);

        return await response.Content.ReadAsStringAsync(ct);
    }

    /// <summary>The IDs of everything the Runtime Manager holds. Any failure to get a complete answer is a <see cref="RuntimeException"/>: "could not look" is never "nothing there".</summary>
    public async Task<IReadOnlyList<string>> ListDeploymentIdsAsync(CancellationToken ct)
    {
        using var response = await SendAsync("list", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.GetAsync("http://runtime/deployments", token));

        if (!response.IsSuccessStatusCode) throw await FailureAsync("list", response, ct);
        var body = await response.Content.ReadFromJsonAsync<DeploymentInventoryResponse>(JsonOptions, ct)
            ?? throw new RuntimeException("Runtime Manager list answered with an empty body");
        return body.DeploymentIds;
    }

    /// <summary>Sets a deployment's custom host names (see <see cref="IRuntimeClient.SetHostnamesAsync"/>).</summary>
    public async Task<bool> SetHostnamesAsync(string deploymentId, IReadOnlyList<string> hostnames, CancellationToken ct)
    {
        using var response = await SendAsync("hostnames", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.PutAsJsonAsync($"http://runtime/deployments/{deploymentId}/hostnames", new HostnamesRequest { Hostnames = hostnames }, JsonOptions, token));
        if (!response.IsSuccessStatusCode) throw await FailureAsync("hostnames", response, ct);
        using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("applied", out var applied) && applied.GetBoolean();
    }

    /// <summary>Sets a deployment's subdomains (see <see cref="IRuntimeClient.SetSubdomainsAsync"/>).</summary>
    public async Task<bool> SetSubdomainsAsync(string deploymentId, IReadOnlyList<string> subdomains, CancellationToken ct)
    {
        using var response = await SendAsync("subdomains", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.PutAsJsonAsync($"http://runtime/deployments/{deploymentId}/subdomains", new SubdomainsRequest { Subdomains = subdomains }, JsonOptions, token));
        if (!response.IsSuccessStatusCode) throw await FailureAsync("subdomains", response, ct);
        using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("applied", out var applied) && applied.GetBoolean();
    }

    // ---- image builds (IImageBuildClient) ----------------------------------------------------------------------------------------

    public async Task<bool> BuilderEnabledAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync("builder", TimeSpan.FromSeconds(10), ct, (client, token) => client.GetAsync("http://runtime/builder", token));
            if (!response.IsSuccessStatusCode) return false;   // a Runtime Manager that predates builds
            using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("enabled", out var enabled) && enabled.GetBoolean();
        }
        catch (RuntimeException) { return false; }
    }

    public async Task StartBuildAsync(string buildId, BuildSpec spec, Func<Stream, CancellationToken, Task> writeSource, CancellationToken ct)
    {
        using var response = await SendAsync("build", options.Value.RuntimeStartTimeout, ct, async (client, token) =>
        {
            using var content = new PushContent(async (stream, t) =>
            {
                await stream.WriteAsync(BuildApiEndpoints.Frame(spec), t);
                await writeSource(stream, t);
            }, token);
            return await client.PostAsync($"http://runtime/builds/{buildId}", content, token);
        });
        if (!response.IsSuccessStatusCode) throw await FailureAsync("build", response, ct);
    }

    public async Task<BuildStatusResponse?> GetBuildAsync(string buildId, CancellationToken ct)
    {
        using var response = await SendAsync("build status", options.Value.RuntimeRequestTimeout, ct, (client, token) => client.GetAsync($"http://runtime/builds/{buildId}", token));
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw await FailureAsync("build status", response, ct);
        return await response.Content.ReadFromJsonAsync<BuildStatusResponse>(JsonOptions, ct);
    }

    public async Task CancelBuildAsync(string buildId, CancellationToken ct)
    {
        using var response = await SendAsync("build cancel", options.Value.RuntimeRequestTimeout, ct, (client, token) => client.DeleteAsync($"http://runtime/builds/{buildId}", token));
        if (!response.IsSuccessStatusCode) throw await FailureAsync("build cancel", response, ct);
    }

    /// <summary>A request body of unknown length, written as it is sent.</summary>
    private sealed class PushContent(Func<Stream, CancellationToken, Task> write, CancellationToken ct) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream, ct);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    /// <summary>What Caddy serves for a custom host name (see <see cref="IRuntimeClient.GetCertificateAsync"/>).</summary>
    public async Task<CertificateStatusResponse?> GetCertificateAsync(string hostname, CancellationToken ct)
    {
        using var response = await SendAsync("certificate", options.Value.RuntimeRequestTimeout, ct,
            (client, token) => client.GetAsync($"http://runtime/certificates/{Uri.EscapeDataString(hostname)}", token));
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw await FailureAsync("certificate", response, ct);
        return await response.Content.ReadFromJsonAsync<CertificateStatusResponse>(JsonOptions, ct);
    }

    /// <summary>Returns true if the Runtime Manager is reachable.</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync("health", options.Value.RuntimeRequestTimeout, ct,
                (client, token) => client.GetAsync("http://runtime/health", token));
            return response.IsSuccessStatusCode;
        }
        catch (RuntimeException)
        {
            return false;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string what, TimeSpan timeout, CancellationToken ct, Func<HttpClient, CancellationToken, Task<HttpResponseMessage>> send)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await send(httpClientFactory.CreateClient("runtime-socket"), timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RuntimeException($"Runtime Manager {what} request timed out after {timeout.TotalSeconds:0} s");
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException)
        {
            throw new RuntimeException($"Runtime Manager {what} request failed: {ex.GetType().Name}", ex);
        }
    }

    private static async Task<RuntimeException> FailureAsync(string what, HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        string? detail = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String)
                detail = d.GetString();
        }
        catch (JsonException) { /* not a problem document */ }

        bool? rolledBack = response.Headers.TryGetValues("X-Awid-Rolled-Back", out var values) && bool.TryParse(values.FirstOrDefault(), out var parsed) ? parsed : null;
        return new RuntimeException($"Runtime Manager rejected {what} request ({response.StatusCode}): {body}", response.StatusCode, detail) { RolledBack = rolledBack };
    }

    /// <summary>Configures the named HTTP client to connect via the Runtime Manager Unix socket.</summary>
    public static SocketsHttpHandler CreateSocketHandler(string socketPath) =>
        new()
        {
            ConnectCallback = async (ctx, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
}

/// <summary>The Runtime Manager could not be reached, timed out, or answered with an error. <see cref="StatusCode"/> is set when it answered.</summary>
public sealed class RuntimeException(string message, HttpStatusCode? statusCode = null, string? detail = null, Exception? inner = null) : Exception(message, inner)
{
    public RuntimeException(string message, Exception inner) : this(message, null, null, inner) { }

    public HttpStatusCode? StatusCode { get; } = statusCode;

    /// <summary>The "detail" of the Runtime Manager's problem document, when it sent one.</summary>
    public string? Detail { get; } = detail;

    /// <summary>Only for a failed replacement: true when the Runtime Manager changed something and the previous container runs again, false when it could not restore it, null when it did not say
    /// (with a refusal status that means it changed nothing; otherwise nothing is known - see <see cref="IRuntimeClient.ReplaceAsync"/>).</summary>
    public bool? RolledBack { get; init; }
}
