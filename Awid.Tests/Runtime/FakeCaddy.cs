using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Awid.Tests.Runtime;

/// <summary>
/// An in-memory Caddy admin API with the semantics observed against a real Caddy 2.11.7 (isolated container, Stage 1): routes are
/// addressed by <c>@id</c> (<c>PATCH</c>/<c>DELETE /id/&lt;id&gt;</c> answer 404 for an unknown id), a <c>PUT</c> to <c>.../routes/0</c> inserts
/// first, the list is <c>null</c> when empty. It holds a Caddyfile-like wildcard route without an id. Not Caddy: the real thing is covered by
/// <c>CaddyAdminIntegrationTests</c> (run when a real Caddy is reachable).
/// </summary>
public sealed class FakeCaddy : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly List<JsonObject> _routes = [];

    public List<string> Log { get; } = [];
    public TimeSpan ListLatency { get; set; }
    public Func<HttpRequestMessage, HttpResponseMessage?>? Interceptor { get; set; }
    public string Server { get; set; } = "deploy";

    public FakeCaddy()
    {
        _routes.Add(JsonNode.Parse("""{"match":[{"host":["awid.tech","*.awid.tech"]}],"handle":[{"handler":"subroute"}]}""")!.AsObject());
    }

    public IReadOnlyList<JsonObject> Routes { get { lock (_sync) return _routes.Select(r => (JsonObject)r.DeepClone()).ToList(); } }

    public JsonObject? Route(string deploymentId) => Routes.FirstOrDefault(r => (string?)r["@id"] == $"deploy-{deploymentId}");

    public IReadOnlyList<string> HostsOf(string host) => Routes.Where(r => r["match"] is JsonArray m && m.Any(x => x?["host"] is JsonArray h && h.Any(y => string.Equals((string?)y, host, StringComparison.OrdinalIgnoreCase))))
        .Select(r => (string?)r["@id"] ?? "(no id)").ToList();

    /// <summary>Removes every managed route, as a Caddy restart without --resume does (the Caddyfile's own route stays).</summary>
    public void Restart() { lock (_sync) _routes.RemoveAll(r => r["@id"] is not null); }

    public void AddRaw(JsonObject route) { lock (_sync) _routes.Insert(0, route); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (_sync) Log.Add($"{request.Method} {path}");
        if (Interceptor?.Invoke(request) is { } intercepted) return intercepted;

        var listPath = $"/config/apps/http/servers/{Server}/routes";
        if (request.Method == HttpMethod.Get && path == listPath)
        {
            string json;
            lock (_sync) json = _routes.Count == 0 ? "null" : new JsonArray(_routes.Select(r => r.DeepClone()).ToArray()).ToJsonString();
            if (ListLatency > TimeSpan.Zero) await Task.Delay(ListLatency, ct);   // a check made now is stale when the write lands
            return Json(HttpStatusCode.OK, json);
        }

        if (path.StartsWith("/id/", StringComparison.Ordinal))
        {
            var id = Uri.UnescapeDataString(path["/id/".Length..]);
            lock (_sync)
            {
                var index = _routes.FindIndex(r => (string?)r["@id"] == id);
                if (index < 0) return Json(HttpStatusCode.NotFound, $$"""{"error":"unknown object ID '{{id}}'"}""");
                if (request.Method == HttpMethod.Patch) { _routes[index] = JsonNode.Parse(body)!.AsObject(); return new HttpResponseMessage(HttpStatusCode.OK); }
                if (request.Method == HttpMethod.Delete) { _routes.RemoveAt(index); return new HttpResponseMessage(HttpStatusCode.OK); }
                if (request.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, _routes[index].ToJsonString());
            }
        }

        if (request.Method == HttpMethod.Put && path == listPath + "/0")
        {
            var route = JsonNode.Parse(body)!.AsObject();
            lock (_sync) _routes.Insert(0, route);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        return Json(HttpStatusCode.BadRequest, """{"error":"not modelled"}""");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

internal sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>Answers the health checker's probes: healthy unless the container address is in <see cref="Unhealthy"/>.</summary>
public sealed class FakeHealthProbe : HttpMessageHandler
{
    public HashSet<string> Unhealthy { get; } = [];
    public bool AllUnhealthy { get; set; }
    public List<string> Probed { get; } = [];
    public List<string> Paths { get; } = [];
    public TimeSpan Latency { get; set; }

    /// <summary>The first this many probes (of any address) are answered 503, whatever else is set: an application that needs a moment to come up.</summary>
    public int FailFirst { get; set; }

    /// <summary>Called with the probed URL, before the answer is chosen (a test uses it to change the world while a probe is in flight).</summary>
    public Action<Uri>? OnProbe { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        int number;
        lock (Probed) { Probed.Add(request.RequestUri!.Host); number = Probed.Count; Paths.Add(request.RequestUri.PathAndQuery); }
        OnProbe?.Invoke(request.RequestUri!);
        if (Latency > TimeSpan.Zero) await Task.Delay(Latency, ct);
        var down = AllUnhealthy || Unhealthy.Contains(request.RequestUri!.Host) || number <= FailFirst;
        return new HttpResponseMessage(down ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
    }
}
