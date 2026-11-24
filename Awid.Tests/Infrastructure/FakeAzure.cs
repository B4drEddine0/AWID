using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Infrastructure;

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed record FakeRequest(string Method, string Path, string Query, string? Authorization, string? Metadata, string Body)
{
    public string PathAndQuery => Query.Length == 0 ? Path : $"{Path}?{Query}";
}

/// <param name="Delay">Wait this long before answering (for timeout tests).</param>
public sealed record FakeReply(int Status, string? Body = null, IReadOnlyDictionary<string, string>? Headers = null, TimeSpan? Delay = null);

/// <summary>How the fake completes a create, delete or generate: the shapes Azure uses for long-running operations.</summary>
public enum FakeLro
{
    /// <summary>200/201 straight away with the result.</summary>
    Sync,

    /// <summary>202 + <c>Azure-AsyncOperation</c> (status document) + <c>Location</c> (final result).</summary>
    AsyncOperation,

    /// <summary>202 + <c>Location</c> only: 202 until done, then the result.</summary>
    LocationOnly,

    /// <summary>PUT only: 201 with <c>provisioningState: Creating</c>; the resource itself reports progress.</summary>
    ProvisioningState,
}

/// <summary>
/// A local stand-in for BOTH Azure services the registry issuer talks to: the Instance Metadata Service identity endpoint and the Azure Resource Manager
/// <c>Microsoft.ContainerRegistry</c> scope-map / token / generateCredentials API. It is strict on purpose: it answers 400 to a wrong api-version, 401 to a wrong or missing bearer
/// token, and 400 to a request body that is not what the API contract allows, so a contract regression in the issuer fails a test instead of passing against a lenient fake.
/// Every request is recorded. Tests inject failures through <see cref="Intercept"/>.
/// </summary>
public sealed partial class FakeAzure : IAsyncDisposable
{
    public const string Subscription = "11111111-2222-3333-4444-555555555555";
    public const string ResourceGroup = "awid-registry-rg";
    public const string RegistryName = "awiddeploy";
    public const string ClientId = "66666666-7777-8888-9999-000000000000";

    private readonly WebApplication _app;
    private readonly object _lock = new();
    private readonly List<FakeRequest> _requests = [];
    private readonly Dictionary<string, string> _scopeMaps = [];   // name -> actions, joined
    private readonly Dictionary<string, string> _tokens = [];      // name -> scope map id
    private readonly Dictionary<string, PendingOperation> _operations = [];
    private readonly Dictionary<string, int> _resourceCreating = [];   // resource path -> polls left while "Creating"
    private int _imdsCalls;

    private sealed class PendingOperation(string kind, string path)
    {
        public string Kind { get; } = kind;
        public string Path { get; } = path;
        public int PollsLeft { get; set; }
        public string? Result { get; set; }
    }

    private FakeAzure(WebApplication app) => _app = app;

    public Uri BaseUri { get; private set; } = null!;

    /// <summary>The token IMDS hands out and ARM accepts.</summary>
    public string AccessToken { get; set; } = "test-arm-token-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

    public int ImdsExpiresInSeconds { get; set; } = 3600;

    /// <summary>Every IMDS answer is delayed by this much (to make concurrent callers overlap).</summary>
    public TimeSpan ImdsDelay { get; set; }

    /// <summary>When set, replaces the default answer to a request. Return null to fall through to the default behaviour.</summary>
    public Func<FakeRequest, FakeReply?>? Intercept { get; set; }

    public FakeLro PutMode { get; set; } = FakeLro.Sync;
    public FakeLro DeleteMode { get; set; } = FakeLro.Sync;
    public FakeLro GenerateMode { get; set; } = FakeLro.Sync;

    /// <summary>Polls that answer "still running" before an asynchronous operation finishes.</summary>
    public int PollsBeforeDone { get; set; } = 2;

    /// <summary>Asynchronous operations end as Failed (with an error message that quotes secret-looking text).</summary>
    public bool FailOperations { get; set; }

    /// <summary>Where generated <c>Location</c>/<c>Azure-AsyncOperation</c>/<c>nextLink</c> URLs point. Defaults to this server; tests aim it at another server to prove it is never followed.</summary>
    public Uri? LinkOrigin { get; set; }

    public int PageSize { get; set; } = 100;

    /// <summary>The password the next generateCredentials returns.</summary>
    public string Password { get; set; } = "pw-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public int ImdsCalls => Volatile.Read(ref _imdsCalls);

    public IReadOnlyList<FakeRequest> Requests { get { lock (_lock) return [.. _requests]; } }

    public IReadOnlyList<FakeRequest> ArmRequests => [.. Requests.Where(r => !r.Path.StartsWith("/metadata", StringComparison.Ordinal))];

    public IReadOnlyList<FakeRequest> ImdsRequests => [.. Requests.Where(r => r.Path.StartsWith("/metadata", StringComparison.Ordinal))];

    public IReadOnlyDictionary<string, string> ScopeMaps { get { lock (_lock) return new Dictionary<string, string>(_scopeMaps); } }

    public IReadOnlyDictionary<string, string> Tokens { get { lock (_lock) return new Dictionary<string, string>(_tokens); } }

    public static string RegistryPath => $"/subscriptions/{Subscription}/resourceGroups/{ResourceGroup}/providers/Microsoft.ContainerRegistry/registries/{RegistryName}";

    public static async Task<FakeAzure> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var fake = new FakeAzure(app);
        app.Run(fake.HandleAsync);   // the pipeline must be complete before the server starts
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        fake.BaseUri = new Uri(address.Replace("[::]", "127.0.0.1"));
        return fake;
    }

    public void SeedScopeMap(string name) { lock (_lock) _scopeMaps[name] = "seeded"; }

    public void SeedToken(string name) { lock (_lock) _tokens[name] = "seeded"; }

    public void RotateAccessToken() => AccessToken = "test-arm-token-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

    // ---- request handling -------------------------------------------------------------------------------------------------------

    private async Task HandleAsync(HttpContext context)
    {
        string body;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8)) body = await reader.ReadToEndAsync();
        var request = new FakeRequest(
            context.Request.Method, context.Request.Path.Value ?? "/", context.Request.QueryString.Value?.TrimStart('?') ?? "",
            context.Request.Headers.Authorization.ToString() is { Length: > 0 } a ? a : null,
            context.Request.Headers.TryGetValue("Metadata", out var m) ? m.ToString() : null, body);
        lock (_lock) _requests.Add(request);

        var reply = Intercept?.Invoke(request) ?? (request.Path.StartsWith("/metadata/", StringComparison.Ordinal) ? Imds(request) : Arm(request));
        if ((reply.Delay ?? (request.Path.StartsWith("/metadata/", StringComparison.Ordinal) ? ImdsDelay : null)) is { } delay && delay > TimeSpan.Zero) await Task.Delay(delay, context.RequestAborted).ContinueWith(_ => { });
        context.Response.StatusCode = reply.Status;
        foreach (var (name, value) in reply.Headers ?? new Dictionary<string, string>()) context.Response.Headers[name] = value;
        if (reply.Body is not null)
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(reply.Body, context.RequestAborted);
        }
    }

    private static FakeReply Json(int status, object body, IReadOnlyDictionary<string, string>? headers = null) => new(status, JsonSerializer.Serialize(body), headers);

    private static FakeReply ArmError(int status, string code, string message = "an error") => Json(status, new { error = new { code, message } });

    private FakeReply Imds(FakeRequest r)
    {
        Interlocked.Increment(ref _imdsCalls);
        var query = System.Web.HttpUtility.ParseQueryString(r.Query);
        if (r.Path != "/metadata/identity/oauth2/token" || r.Method != "GET") return new FakeReply(404);
        if (!string.Equals(r.Metadata, "true", StringComparison.OrdinalIgnoreCase)) return Json(400, new { error = "invalid_request", error_description = "Required metadata header not specified or not correct" });
        if (query["api-version"] != "2018-02-01" || query["resource"] != "https://management.azure.com/") return Json(400, new { error = "invalid_request", error_description = "bad parameters" });
        if (!string.Equals(query["client_id"], ClientId, StringComparison.OrdinalIgnoreCase)) return Json(400, new { error = "invalid_request", error_description = "Identity not found" });

        var expiresOn = DateTimeOffset.UtcNow.AddSeconds(ImdsExpiresInSeconds).ToUnixTimeSeconds().ToString();
        return Json(200, new
        {
            access_token = AccessToken, client_id = ClientId, expires_in = ImdsExpiresInSeconds.ToString(), expires_on = expiresOn,
            ext_expires_in = ImdsExpiresInSeconds.ToString(), not_before = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), resource = "https://management.azure.com/", token_type = "Bearer",
        });
    }

    private FakeReply Arm(FakeRequest r)
    {
        if (r.Authorization != $"Bearer {AccessToken}") return ArmError(401, "InvalidAuthenticationToken");

        // Poll endpoints.
        var poll = OperationRoute().Match(r.Path);
        if (poll.Success) return Poll(poll.Groups["kind"].Value, poll.Groups["id"].Value);

        if (!r.Query.Split('&').Contains("api-version=2025-04-01")) return ArmError(400, "InvalidApiVersionParameter");
        var route = RegistryRoute().Match(r.Path);
        if (!route.Success) return ArmError(404, "ResourceNotFound");
        var kind = route.Groups["kind"].Value;
        var name = route.Groups["name"].Success ? route.Groups["name"].Value : null;

        if (kind == "generateCredentials") return r.Method == "POST" && name is null ? Generate(r) : ArmError(405, "MethodNotAllowed");
        if (name is null) return r.Method == "GET" ? List(kind, r) : ArmError(405, "MethodNotAllowed");
        if (!NameRegex().IsMatch(name)) return ArmError(400, "InvalidParameter");

        return r.Method switch
        {
            "PUT" when kind == "scopeMaps" => PutScopeMap(name, r),
            "PUT" when kind == "tokens" => PutToken(name, r),
            "GET" => GetResource(kind, name, r.Path),
            "DELETE" => Delete(kind, name, r.Path),
            _ => ArmError(405, "MethodNotAllowed"),
        };
    }

    private FakeReply PutScopeMap(string name, FakeRequest r)
    {
        JsonElement properties;
        try { properties = JsonDocument.Parse(r.Body).RootElement.GetProperty("properties"); } catch { return ArmError(400, "InvalidRequestContent"); }
        if (!properties.TryGetProperty("actions", out var actionsElement) || actionsElement.ValueKind != JsonValueKind.Array) return ArmError(400, "InvalidRequestContent");
        var actions = actionsElement.EnumerateArray().Select(a => a.GetString() ?? "").ToList();
        // The contract the Gateway promises: exactly read and write on ONE user's namespace.
        var pattern = ActionRegex();
        if (actions.Count != 2 || actions.Any(a => !pattern.IsMatch(a))) return ArmError(400, "InvalidScopeMapActions");
        var namespaces = actions.Select(a => pattern.Match(a).Groups["ns"].Value).Distinct().ToList();
        if (namespaces.Count != 1 || actions.Select(a => pattern.Match(a).Groups["verb"].Value).Order().SequenceEqual(["read", "write"]) == false) return ArmError(400, "InvalidScopeMapActions");

        lock (_lock) _scopeMaps[name] = string.Join(",", actions);
        return Lro(PutMode, "put", $"{RegistryPath}/scopeMaps/{name}", ResourceBody(name, "scopeMaps", "Succeeded"));
    }

    private FakeReply PutToken(string name, FakeRequest r)
    {
        string scopeMapId, status;
        try
        {
            var properties = JsonDocument.Parse(r.Body).RootElement.GetProperty("properties");
            scopeMapId = properties.GetProperty("scopeMapId").GetString() ?? "";
            status = properties.GetProperty("status").GetString() ?? "";
        }
        catch { return ArmError(400, "InvalidRequestContent"); }

        var scopeMapName = scopeMapId.StartsWith($"{RegistryPath}/scopeMaps/", StringComparison.Ordinal) ? scopeMapId[($"{RegistryPath}/scopeMaps/").Length..] : null;
        lock (_lock)
        {
            if (scopeMapName is null || !_scopeMaps.ContainsKey(scopeMapName)) return ArmError(400, "ScopeMapNotFound");
            if (status != "enabled") return ArmError(400, "InvalidRequestContent");
            _tokens[name] = scopeMapId;
        }

        return Lro(PutMode, "put", $"{RegistryPath}/tokens/{name}", ResourceBody(name, "tokens", "Succeeded"));
    }

    private FakeReply Generate(FakeRequest r)
    {
        string tokenId, expiry, name;
        try
        {
            var root = JsonDocument.Parse(r.Body).RootElement;
            tokenId = root.GetProperty("tokenId").GetString() ?? "";
            expiry = root.GetProperty("expiry").GetString() ?? "";
            name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        }
        catch { return ArmError(400, "InvalidRequestContent"); }

        if (name != "password1") return ArmError(400, "PasswordNameRequired");   // without a name Azure would generate both slots: the Gateway must always name one
        if (!DateTimeOffset.TryParse(expiry, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out _) || !expiry.EndsWith('Z')) return ArmError(400, "InvalidExpiry");
        var tokenName = tokenId.StartsWith($"{RegistryPath}/tokens/", StringComparison.Ordinal) ? tokenId[($"{RegistryPath}/tokens/").Length..] : null;
        lock (_lock) { if (tokenName is null || !_tokens.ContainsKey(tokenName)) return ArmError(400, "TokenNotFound"); }

        var result = JsonSerializer.Serialize(new
        {
            username = tokenName,
            passwords = new[] { new { creationTime = DateTimeOffset.UtcNow.ToString("O"), expiry, name, value = Password } },
        });
        return Lro(GenerateMode, "post", $"{RegistryPath}/generateCredentials", result);
    }

    private FakeReply GetResource(string kind, string name, string path)
    {
        lock (_lock)
        {
            var exists = kind == "scopeMaps" ? _scopeMaps.ContainsKey(name) : _tokens.ContainsKey(name);
            if (!exists) return ArmError(404, "ResourceNotFound");
            if (_resourceCreating.TryGetValue(path, out var left) && left > 0)
            {
                _resourceCreating[path] = left - 1;
                return new FakeReply(200, ResourceBody(name, kind, FailOperations ? "Failed" : "Creating"), new Dictionary<string, string> { ["Retry-After"] = "0" });
            }
        }

        return new FakeReply(200, ResourceBody(name, kind, FailOperations ? "Failed" : "Succeeded"));
    }

    private FakeReply Delete(string kind, string name, string path)
    {
        lock (_lock)
        {
            var removed = kind == "scopeMaps" ? _scopeMaps.Remove(name) : _tokens.Remove(name);
            if (!removed) return ArmError(404, "ResourceNotFound");
        }

        return Lro(DeleteMode, "delete", path, null);
    }

    private FakeReply List(string kind, FakeRequest r)
    {
        List<string> names;
        lock (_lock) names = [.. (kind == "scopeMaps" ? _scopeMaps.Keys : _tokens.Keys).Order(StringComparer.Ordinal)];
        var skip = int.TryParse(System.Web.HttpUtility.ParseQueryString(r.Query)["$skip"], out var s) ? s : 0;
        var page = names.Skip(skip).Take(PageSize).Select(n => new { name = n, id = $"{RegistryPath}/{kind}/{n}" }).ToList();
        var origin = (LinkOrigin ?? BaseUri).GetLeftPart(UriPartial.Authority);
        object body = skip + PageSize < names.Count
            ? new { value = page, nextLink = $"{origin}{RegistryPath}/{kind}?api-version=2025-04-01&$skip={skip + PageSize}" }
            : new { value = page };
        return Json(200, body);
    }

    private static string ResourceBody(string name, string kind, string provisioningState) =>
        JsonSerializer.Serialize(new { id = $"{RegistryPath}/{kind}/{name}", name, properties = new { provisioningState } });

    // ---- long-running operations -------------------------------------------------------------------------------------------------

    private FakeReply Lro(FakeLro mode, string kind, string path, string? syncBody)
    {
        var origin = (LinkOrigin ?? BaseUri).GetLeftPart(UriPartial.Authority);
        string NewOperation()
        {
            var id = Guid.NewGuid().ToString("N");
            lock (_lock) _operations[id] = new PendingOperation(kind, path) { PollsLeft = PollsBeforeDone, Result = syncBody };
            return id;
        }

        switch (mode)
        {
            case FakeLro.Sync:
                return kind == "delete" ? new FakeReply(200) : new FakeReply(kind == "put" ? 201 : 200, syncBody);
            case FakeLro.ProvisioningState when kind == "put":
                lock (_lock) _resourceCreating[path] = PollsBeforeDone;
                return new FakeReply(201, syncBody!.Replace("\"Succeeded\"", FailOperations ? "\"Failed\"" : "\"Creating\""));
            case FakeLro.ProvisioningState:
                goto case FakeLro.Sync;
            case FakeLro.AsyncOperation:
            {
                var id = NewOperation();
                return new FakeReply(202, null, new Dictionary<string, string>
                {
                    ["Azure-AsyncOperation"] = $"{origin}/subscriptions/{Subscription}/providers/Microsoft.ContainerRegistry/locations/westeurope/operationStatuses/{id}?api-version=2025-04-01",
                    ["Location"] = $"{origin}/subscriptions/{Subscription}/providers/Microsoft.ContainerRegistry/locations/westeurope/operationResults/{id}?api-version=2025-04-01",
                    ["Retry-After"] = "0",
                });
            }
            default:
            {
                var id = NewOperation();
                return new FakeReply(202, null, new Dictionary<string, string>
                {
                    ["Location"] = $"{origin}/subscriptions/{Subscription}/providers/Microsoft.ContainerRegistry/locations/westeurope/operationResults/{id}?api-version=2025-04-01",
                    ["Retry-After"] = "0",
                });
            }
        }
    }

    private FakeReply Poll(string kind, string id)
    {
        lock (_lock)
        {
            if (!_operations.TryGetValue(id, out var op)) return ArmError(404, "OperationNotFound");
            var running = op.PollsLeft > 0;
            if (running) op.PollsLeft--;

            if (kind == "operationStatuses")
            {
                if (running) return Json(200, new { status = "InProgress" }, new Dictionary<string, string> { ["Retry-After"] = "0" });
                return FailOperations
                    ? Json(200, new { status = "Failed", error = new { code = "InternalServerError", message = "boom: password=hunter2 token=eyJhbGciOi.secret" } })
                    : Json(200, new { status = "Succeeded" });
            }

            // operationResults (Location)
            if (running) return new FakeReply(202, null, new Dictionary<string, string> { ["Retry-After"] = "0" });
            if (FailOperations) return ArmError(500, "InternalServerError", "boom: password=hunter2");
            return op.Kind switch
            {
                "delete" => new FakeReply(204),
                "put" => new FakeReply(200, op.Result),
                _ => new FakeReply(200, op.Result),
            };
        }
    }

    [GeneratedRegex(@"^/subscriptions/" + Subscription + @"/providers/Microsoft\.ContainerRegistry/locations/[a-z0-9]+/(?<kind>operationStatuses|operationResults)/(?<id>[0-9a-f]{32})$")]
    private static partial Regex OperationRoute();

    [GeneratedRegex(@"^/subscriptions/" + Subscription + @"/resourceGroups/" + ResourceGroup + @"/providers/Microsoft\.ContainerRegistry/registries/" + RegistryName + @"/(?<kind>scopeMaps|tokens|generateCredentials)(/(?<name>[^/]+))?$")]
    private static partial Regex RegistryRoute();

    [GeneratedRegex("^[a-zA-Z0-9_-]{5,50}$")]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"^repositories/(?<ns>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/\*/content/(?<verb>read|write)$")]
    private static partial Regex ActionRegex();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>Collects everything a component logs, so a test can prove a secret never reached a log.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyCollection<string> Lines => [.. _lines];

    public ILogger CreateLogger(string categoryName) => new Capture(_lines);

    public void Dispose() { }

    private sealed class Capture(ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : " | " + exception)}");
    }
}
