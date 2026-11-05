using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Awid.Release;

public sealed record BlobContent(byte[] Data, string ETag);

/// <summary>
/// The few Blob Storage REST operations publishing needs, with conditional writes so that nothing is replaced
/// by accident. Writes authenticate with a Microsoft Entra access token (the workflow's OIDC login); reads can
/// also be made anonymously, which is how visitors see the container.
/// </summary>
public sealed class BlobContainer(HttpClient http, Uri containerUrl, string? bearerToken)
{
    private const string ApiVersion = "2023-11-03";

    public Uri ContainerUrl { get; } = containerUrl.AbsoluteUri.EndsWith('/') ? containerUrl : new Uri(containerUrl.AbsoluteUri + "/");

    public Uri UrlOf(string name) => new(ContainerUrl, name);

    /// <summary>Creates the blob only if it does not exist. False if one already exists (it is left untouched).</summary>
    public async Task<bool> CreateAsync(string name, byte[] data, string contentType, string cacheControl, CancellationToken ct) =>
        await PutAsync(name, data, contentType, cacheControl, condition: ("If-None-Match", "*"), ct);

    /// <summary>
    /// Replaces the blob only if it is still the version that was read (its ETag), or creates it only if it was absent
    /// (etag null). False if someone else changed it in the meantime.
    /// </summary>
    public async Task<bool> ReplaceAsync(string name, byte[] data, string contentType, string cacheControl, string? expectedETag, CancellationToken ct) =>
        await PutAsync(name, data, contentType, cacheControl, condition: expectedETag is null ? ("If-None-Match", "*") : ("If-Match", expectedETag), ct);

    public async Task<BlobContent?> GetAsync(string name, CancellationToken ct, bool anonymous = false) =>
        await GetAsync(UrlOf(name), anonymous ? null : bearerToken, ct);

    public async Task<BlobContent?> GetAsync(Uri url, string? token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null) Authorize(request, token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new ReleaseException($"GET {Describe(url)} failed: HTTP {(int)response.StatusCode}.");
        return new BlobContent(await response.Content.ReadAsByteArrayAsync(ct), response.Headers.ETag?.Tag ?? "");
    }

    private async Task<bool> PutAsync(string name, byte[] data, string contentType, string cacheControl, (string Header, string Value) condition, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, UrlOf(name)) { Content = new ByteArrayContent(data) };
        Authorize(request, bearerToken ?? throw new ReleaseException("Writing to the release container needs an access token."));
        request.Headers.Add("x-ms-blob-type", "BlockBlob");
        request.Headers.Add("x-ms-blob-content-type", contentType);
        request.Headers.Add("x-ms-blob-cache-control", cacheControl);
        request.Headers.TryAddWithoutValidation(condition.Header, condition.Value);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        // The service rejects the upload if the body it received does not hash to this.
        request.Content.Headers.ContentMD5 = MD5.HashData(data);

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Created) return true;
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed) return false;
        throw new ReleaseException($"Upload of {name} failed: HTTP {(int)response.StatusCode}.");
    }

    private static void Authorize(HttpRequestMessage request, string token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("x-ms-version", ApiVersion);
        request.Headers.Add("x-ms-date", DateTimeOffset.UtcNow.ToString("R"));
    }

    // Never print query strings: a URL could carry a SAS token.
    private static string Describe(Uri url) => url.GetLeftPart(UriPartial.Path);
}

public sealed class ReleaseException(string message) : Exception(message);
