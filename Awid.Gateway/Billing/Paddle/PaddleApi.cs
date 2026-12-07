using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Billing.Paddle;

/// <summary>A refusal or failure of the Paddle API: the HTTP status and Paddle's error code. Never holds the API key or a request body.</summary>
public sealed class PaddleApiException(int status, string? code, string? detail)
    : HttpRequestException($"The Paddle API answered {status}{(code is null ? "" : $" ({code})")}.")
{
    public int Status { get; } = status;
    public string? Code { get; } = code;
    /// <summary>Paddle's explanation, for the logs (it names fields and ids, never a secret).</summary>
    public string? Detail { get; } = detail;
    public bool IsClientError => Status is >= 400 and < 500;
}

/// <summary>
/// The Paddle Billing API: the host follows the configured environment (<see cref="PaddleCatalogOptions.ApiBaseUrl"/>: the sandbox's, or api.paddle.com only for a validated live
/// configuration) and cannot be set separately; the API key belongs to that environment (checked at startup). Requests and answers
/// are JSON in snake_case; an answer is the entity in <c>data</c>. The key is sent per request and never logged.
/// </summary>
public sealed class PaddleApi(IHttpClientFactory clients, IOptions<PaddleCatalogOptions> options)
{
    public const string HttpClientName = "paddle";
    /// <summary>The largest answer read (a page of 30 transactions is far below it).</summary>
    public const int MaxAnswerBytes = 2 * 1024 * 1024;

    public Task<JsonElement> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, path, null, ct);
    public Task<JsonElement> PostAsync(string path, object body, CancellationToken ct) => SendAsync(HttpMethod.Post, path, body, ct);
    public Task<JsonElement> PatchAsync(string path, object body, CancellationToken ct) => SendAsync(HttpMethod.Patch, path, body, ct);

    /// <summary>The <c>data</c> of the answer (an entity, or an array for a list).</summary>
    public async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        if (path.Contains("://", StringComparison.Ordinal) || !path.StartsWith('/')) throw new InvalidOperationException("Paddle API paths are relative to the configured Paddle API host.");
        using var request = new HttpRequestMessage(method, options.Value.ApiBaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.ApiKey);
        request.Headers.Add("Paddle-Version", "1");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await clients.CreateClient(HttpClientName).SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null, detail = null;
            try
            {
                using var error = JsonDocument.Parse(text);
                if (error.RootElement.TryGetProperty("error", out var e))
                {
                    code = e.TryGetProperty("code", out var c) ? c.GetString() : null;
                    detail = e.TryGetProperty("detail", out var d) ? d.GetString() : null;
                }
            }
            catch (JsonException) { }
            throw new PaddleApiException((int)response.StatusCode, code, detail);
        }
        using var answer = JsonDocument.Parse(text);
        return answer.RootElement.TryGetProperty("data", out var data) ? data.Clone() : throw new JsonException("A Paddle API answer without data.");
    }
}
