using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Awid.Cli.Deploy;

/// <summary>A refusal from <c>/api/registry/*</c>, with the stable problem <see cref="Code"/> the Gateway sends. The message never contains a password.</summary>
public sealed class RegistryApiException(
    string code, int statusCode, string message, TimeSpan? retryAfter = null, Guid? credentialId = null, DateTimeOffset? expiresAt = null) : Exception(message)
{
    /// <summary>The problem code (<c>REGISTRY_CREDENTIAL_ACTIVE</c>, <c>REGISTRY_RATE_LIMITED</c>, <c>REGISTRY_PAUSED</c>, ...), or <c>UNAUTHENTICATED</c> for a 401, or <c>UNKNOWN</c>.</summary>
    public string Code { get; } = code;

    public int StatusCode { get; } = statusCode;

    /// <summary>When waiting helps, how long (from <c>Retry-After</c>).</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>For REGISTRY_CREDENTIAL_ACTIVE: the credential that is in the way.</summary>
    public Guid? CredentialId { get; } = credentialId;

    public DateTimeOffset? ExpiresAt { get; } = expiresAt;
}

public sealed record RegistryActiveCredential(Guid CredentialId, string State, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);

/// <summary><c>GET /api/registry</c>.</summary>
public sealed record RegistryStatus(
    string Registry, string Namespace, int CredentialLifetimeMinutes, string Access, bool Paused, RegistryActiveCredential? ActiveCredential, int LimitPerHour, int UsedLastHour);

/// <summary>
/// What <c>POST /api/registry/credentials</c> returned. The only holder of the password in the CLI; <see cref="ToString"/> hides it so it cannot leak through a
/// log line, an exception message or a debugger string.
/// </summary>
public sealed class IssuedRegistryCredential(Guid credentialId, string registry, string username, string password, DateTimeOffset expiresAt, string repositoryPrefix)
{
    public Guid CredentialId { get; } = credentialId;

    public string Registry { get; } = registry;

    public string Username { get; } = username;

    public string Password { get; } = password;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    /// <summary>Every image reference that credential may push must start with this followed by <c>/</c>: <c>{registry}/{user id}</c>.</summary>
    public string RepositoryPrefix { get; } = repositoryPrefix;

    public override string ToString() => $"IssuedRegistryCredential {{ Id = {CredentialId}, Registry = {Registry}, Username = {Username}, Password = ***, ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>
/// The CLI's side of <c>/api/registry/*</c>. The HttpClient must carry the bearer token and allow at least 70 s (issuing makes several Azure calls; the server's own
/// deadline is 45 s); individual calls bound themselves.
/// </summary>
public sealed class RegistryApiClient(HttpClient http, TimeSpan? issueTimeout = null, TimeSpan? defaultTimeout = null)
{
    public static readonly TimeSpan IssueTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _issueTimeout = issueTimeout ?? IssueTimeout;
    private readonly TimeSpan _defaultTimeout = defaultTimeout ?? DefaultTimeout;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The user's registry status, or null when the platform has no registry credential feature (HTTP 404): the CLI then pushes with the user's own docker login, as before.</summary>
    public async Task<RegistryStatus?> GetStatusAsync(CancellationToken cancellationToken)
    {
        using var timeout = Bounded(_defaultTimeout, cancellationToken);
        using var response = await SendAsync(HttpMethod.Get, "/api/registry", timeout.Token, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await ThrowIfFailedAsync(response, timeout.Token);
        var dto = await response.Content.ReadFromJsonOrThrowAsync<StatusDto>(Json, timeout.Token);
        return new RegistryStatus(dto.Registry, dto.Namespace, dto.CredentialLifetimeMinutes, dto.Access, dto.Paused, dto.ActiveCredential, dto.Issuance?.LimitPerHour ?? 0, dto.Issuance?.UsedLastHour ?? 0);
    }

    /// <summary>The wire shape of <c>GET /api/registry</c> (the issuance numbers are nested).</summary>
    private sealed record StatusDto(string Registry, string Namespace, int CredentialLifetimeMinutes, string Access, bool Paused, RegistryActiveCredential? ActiveCredential, IssuanceDto? Issuance);

    private sealed record IssuanceDto(int LimitPerHour, int UsedLastHour);

    public async Task<IssuedRegistryCredential> IssueAsync(CancellationToken cancellationToken)
    {
        using var timeout = Bounded(_issueTimeout, cancellationToken);
        using var response = await SendAsync(HttpMethod.Post, "/api/registry/credentials", timeout.Token, cancellationToken);
        await ThrowIfFailedAsync(response, timeout.Token);
        if (response.StatusCode != HttpStatusCode.Created) throw new RegistryApiException("UNKNOWN", (int)response.StatusCode, $"Unexpected response {(int)response.StatusCode} to the credential request.");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        var root = document.RootElement;
        try
        {
            return new IssuedRegistryCredential(
                root.GetProperty("credentialId").GetGuid(), root.GetProperty("registry").GetString()!, root.GetProperty("username").GetString()!,
                root.GetProperty("password").GetString()!, root.GetProperty("expiresAt").GetDateTimeOffset(), root.GetProperty("repositoryPrefix").GetString()!);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new RegistryApiException("UNKNOWN", 201, "The platform's credential response was not understood.");   // never echo the body: it holds the password
        }
    }

    /// <summary>Revokes a credential by id, or (null) the current one. True when revoked (or already being revoked), false when there was nothing to revoke (404).</summary>
    public async Task<bool> RevokeAsync(Guid? credentialId, CancellationToken cancellationToken)
    {
        using var timeout = Bounded(_defaultTimeout, cancellationToken);
        using var response = await SendAsync(HttpMethod.Delete, $"/api/registry/credentials/{(credentialId is { } id ? id.ToString("D") : "current")}", timeout.Token, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await ThrowIfFailedAsync(response, timeout.Token);
        return true;
    }

    // ---- plumbing ---------------------------------------------------------------------------------------------------------------

    private static CancellationTokenSource Bounded(TimeSpan limit, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(limit);
        return source;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, CancellationToken boundedToken, CancellationToken callerToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get) request.Headers.TryAddWithoutValidation("X-Awid-Csrf", "1");
        try
        {
            return await http.SendAsync(request, boundedToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new RegistryApiException("TIMEOUT", 0, "The platform did not answer in time. Try again.");
        }
        catch (HttpRequestException e)
        {
            throw new RegistryApiException("UNREACHABLE", 0, $"Could not reach the platform ({e.Message}).");
        }
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        var retryAfter = response.Headers.RetryAfter is { } header ? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null) : null;

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RegistryApiException("UNAUTHENTICATED", status, "Not authenticated: the token is missing, invalid, expired or revoked. Run 'awid login' to sign in again.");

        string? code = null, title = null;
        Guid? credentialId = null;
        DateTimeOffset? expiresAt = null;
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (root.TryGetProperty("credentialId", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var guid)) credentialId = guid;
                if (root.TryGetProperty("expiresAt", out var e) && e.ValueKind == JsonValueKind.String && e.TryGetDateTimeOffset(out var when)) expiresAt = when;
            }
        }
        catch (JsonException)
        {
            // a non-JSON error body: the status says enough
        }

        throw new RegistryApiException(code ?? "UNKNOWN", status, title ?? $"The platform answered HTTP {status}.", retryAfter, credentialId, expiresAt);
    }
}

internal static class HttpContentExtensions
{
    public static async Task<T> ReadFromJsonOrThrowAsync<T>(this HttpContent content, JsonSerializerOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<T>(content, options, cancellationToken)
                ?? throw new RegistryApiException("UNKNOWN", 200, "The platform's answer was empty.");
        }
        catch (JsonException)
        {
            throw new RegistryApiException("UNKNOWN", 200, "The platform's answer was not understood.");
        }
    }
}
