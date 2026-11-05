using System.Net;
using System.Security.Cryptography;

namespace Awid.Tests.Release;

/// <summary>
/// An in-memory stand-in for one Blob Storage container plus the awid.dev front, with the conditional-write
/// rules the real service applies (If-None-Match: * conflicts with an existing blob, If-Match needs the
/// current ETag, Content-MD5 must match the body). Tests can make any request fail.
/// </summary>
public sealed class FakeBlobStorage : HttpMessageHandler
{
    public const string ContainerUrl = "https://awidreleaseexample.blob.core.windows.net/releases/";
    public const string PublicUrl = "https://awid.dev/releases/";

    public sealed record Blob(byte[] Data, string ETag, string ContentType, string CacheControl);

    public Dictionary<string, Blob> Blobs { get; } = new();
    public List<string> Log { get; } = new();

    /// <summary>Return a response to fail a request; null lets it through.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    private int _etag;

    public void Seed(string name, byte[] data) => Blobs[name] = new Blob(data, NextETag(), "application/octet-stream", "");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        var name = url.StartsWith(ContainerUrl) ? url[ContainerUrl.Length..] : url.StartsWith(PublicUrl) ? url[PublicUrl.Length..] : throw new InvalidOperationException($"unexpected URL {url}");
        var anonymous = request.Headers.Authorization is null;
        Log.Add($"{request.Method} {(url.StartsWith(PublicUrl) ? "public:" : anonymous ? "anon:" : "")}{name}");

        if (Intercept?.Invoke(request) is { } injected) return injected;

        if (request.Method == HttpMethod.Get)
        {
            if (!Blobs.TryGetValue(name, out var blob)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(blob.Data) };
            ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(blob.ETag);
            return ok;
        }

        if (request.Method != HttpMethod.Put) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        if (anonymous) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        if (!MD5.HashData(body).AsSpan().SequenceEqual(request.Content.Headers.ContentMD5)) return new HttpResponseMessage(HttpStatusCode.BadRequest);

        var exists = Blobs.TryGetValue(name, out var current);
        if (request.Headers.TryGetValues("If-None-Match", out var none) && none.Single() == "*" && exists) return new HttpResponseMessage(HttpStatusCode.Conflict);
        if (request.Headers.TryGetValues("If-Match", out var match) && (!exists || current!.ETag != match.Single())) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);

        Blobs[name] = new Blob(body, NextETag(), request.Headers.GetValues("x-ms-blob-content-type").Single(), request.Headers.GetValues("x-ms-blob-cache-control").Single());
        return new HttpResponseMessage(HttpStatusCode.Created);
    }

    private string NextETag() => $"\"0x{++_etag:X8}\"";
}
