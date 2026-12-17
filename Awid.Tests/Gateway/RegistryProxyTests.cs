using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Awid.Gateway;
using Awid.Gateway.Registry;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary>The registry under AWID's own name: what a client can see never names the real one.</summary>
public class RegistryProxyTests
{
    private const string Real = "accountname.azurecr.io";
    private const string Public = "registry.awid.test";
    private static readonly string Digest = "sha256:" + new string('a', 64);

    private sealed class Upstream(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string Method, string Url, string? Authorization, string Body)> Requests { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return answer(request);
        }
    }

    private sealed class Rig : IDisposable
    {
        public Upstream Upstream { get; }
        private readonly RegistryProxyMiddleware _proxy;
        public bool PassedOn { get; private set; }

        public Rig(Func<HttpRequestMessage, HttpResponseMessage> answer, bool enabled = true, string publicHost = Public)
        {
            Upstream = new Upstream(answer);
            var options = new GatewayOptions { PublicScheme = "https" };
            options.Registry.Enabled = enabled;
            options.Registry.LoginServer = Real;
            options.Registry.PublicHost = publicHost;
            _proxy = new RegistryProxyMiddleware(_ => { PassedOn = true; return Task.CompletedTask; }, Options.Create(options), Upstream, NullLogger<RegistryProxyMiddleware>.Instance);
        }

        public async Task<(int Status, string Headers, string Body, HttpResponse Response)> SendAsync(string method, string url, string? authorization = null, string? form = null, string host = Public)
        {
            var http = new DefaultHttpContext();
            http.Request.Method = method;
            http.Request.Host = new HostString(host);
            var cut = url.IndexOf('?');
            http.Request.Path = cut < 0 ? url : url[..cut];
            http.Request.QueryString = new QueryString(cut < 0 ? "" : url[cut..]);
            if (authorization is not null) http.Request.Headers.Authorization = authorization;
            if (form is not null)
            {
                http.Request.ContentType = "application/x-www-form-urlencoded";
                http.Request.ContentLength = form.Length;
                http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(form));
            }
            var body = new MemoryStream();
            http.Response.Body = body;
            await _proxy.InvokeAsync(http);
            return (http.Response.StatusCode, string.Join("\n", http.Response.Headers.Select(h => $"{h.Key}: {h.Value}")), Encoding.UTF8.GetString(body.ToArray()), http.Response);
        }

        /// <summary>Signs in and returns the token a client holds.</summary>
        public async Task<string> TokenAsync()
        {
            var (status, _, body, _) = await SendAsync("GET", $"/oauth2/token?service={Public}&scope=repository:u/app:pull,push", "Basic dTpw");
            Assert.Equal(200, status);
            return System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
        }

        public void Dispose() => _proxy.Dispose();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Token() => Json(HttpStatusCode.OK, "{\"access_token\":\"REAL-JWT-naming-accountname\",\"refresh_token\":\"REAL-REFRESH\"}");
    private static void NoLeak(params string[] texts) => Assert.All(texts, t => { Assert.DoesNotContain("accountname", t, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("azurecr", t, StringComparison.OrdinalIgnoreCase); });

    [Fact]
    public async Task A_request_without_a_token_is_answered_here_with_awids_own_name()
    {
        using var rig = new Rig(_ => throw new InvalidOperationException("nothing may be forwarded"));

        foreach (var authorization in new[] { null, "Bearer made-up", "Basic dTpw" })
        {
            var (status, headers, body, response) = await rig.SendAsync("PUT", $"/v2/u/app/manifests/latest", authorization);

            Assert.Equal(401, status);
            Assert.Equal($"Bearer realm=\"https://{Public}/oauth2/token\",service=\"{Public}\",scope=\"repository:u/app:pull,push\"", response.Headers.WWWAuthenticate.ToString());
            NoLeak(headers, body);
        }
        Assert.Empty(rig.Upstream.Requests);
    }

    [Fact]
    public async Task Signing_in_gives_a_sealed_token_that_only_this_registry_can_open()
    {
        using var rig = new Rig(request => request.RequestUri!.AbsolutePath == "/oauth2/token" ? Token() : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });

        var token = await rig.TokenAsync();
        NoLeak(token);
        Assert.DoesNotContain("REAL-JWT", token, StringComparison.Ordinal);
        Assert.StartsWith($"https://{Real}/oauth2/token?service={Real}&", rig.Upstream.Requests[0].Url, StringComparison.Ordinal);
        Assert.Equal("Basic dTpw", rig.Upstream.Requests[0].Authorization);

        Assert.Equal(200, (await rig.SendAsync("GET", $"/v2/u/app/manifests/{Digest}", "Bearer " + token)).Status);
        Assert.Equal($"https://{Real}/v2/u/app/manifests/{Digest}", rig.Upstream.Requests[1].Url);
        Assert.Equal("Bearer REAL-JWT-naming-accountname", rig.Upstream.Requests[1].Authorization);
    }

    [Fact]
    public async Task A_refused_credential_says_nothing_about_who_refused_it()
    {
        using var rig = new Rig(_ => Json(HttpStatusCode.Unauthorized, $"{{\"errors\":[{{\"message\":\"token of {Real} expired\"}}]}}"));

        var (status, headers, body, _) = await rig.SendAsync("POST", "/oauth2/token", form: $"grant_type=password&service={Public}&username=u&password=p&scope=x");

        Assert.Equal(401, status);
        Assert.Contains("It may have expired", body, StringComparison.Ordinal);
        NoLeak(headers, body);
        Assert.Contains($"service={Real}", rig.Upstream.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_upload_goes_on_at_awids_own_address_and_an_error_is_translated()
    {
        using var rig = new Rig(request => request.RequestUri!.AbsolutePath switch
        {
            "/oauth2/token" => Token(),
            "/v2/u/app/blobs/uploads/" => new HttpResponseMessage(HttpStatusCode.Accepted) { Headers = { Location = new Uri($"https://{Real}/v2/u/app/blobs/uploads/1?_state=x") }, Content = new StringContent("") },
            _ => Json(HttpStatusCode.Forbidden, $"{{\"errors\":[{{\"code\":\"DENIED\",\"message\":\"{Real}: no access\",\"detail\":[{{\"Name\":\"{Real.ToUpperInvariant()}\"}}]}}]}}"),
        });
        var bearer = "Bearer " + await rig.TokenAsync();

        var upload = await rig.SendAsync("POST", "/v2/u/app/blobs/uploads/", bearer);
        Assert.Equal(202, upload.Status);
        Assert.Equal("/v2/u/app/blobs/uploads/1?_state=x", upload.Response.Headers.Location.ToString());

        var denied = await rig.SendAsync("PUT", "/v2/other/app/manifests/latest", bearer);
        Assert.Equal(403, denied.Status);
        Assert.Contains("DENIED", denied.Body, StringComparison.Ordinal);
        NoLeak(upload.Headers, denied.Headers, denied.Body);
    }

    [Fact]
    public async Task A_layer_is_read_from_the_storage_here_and_the_client_is_not_sent_there()
    {
        using var rig = new Rig(request => request.RequestUri!.Host.EndsWith(".blob.core.windows.net", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("LAYER") }
            : request.RequestUri.AbsolutePath == "/oauth2/token" ? Token()
            : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri("https://accountname1.blob.core.windows.net/x?sig=s") } });

        var (status, headers, body, _) = await rig.SendAsync("GET", $"/v2/u/app/blobs/{Digest}", "Bearer " + await rig.TokenAsync());

        Assert.Equal(200, status);
        Assert.Equal("LAYER", body);
        NoLeak(headers);
        Assert.Null(rig.Upstream.Requests[^1].Authorization);   // the registry's token is not for the storage
    }

    [Fact]
    public async Task A_redirect_to_anywhere_else_is_not_followed()
    {
        using var rig = new Rig(request => request.RequestUri!.AbsolutePath == "/oauth2/token" ? Token() : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri("https://169.254.169.254/x") } });

        Assert.Equal(503, (await rig.SendAsync("GET", $"/v2/u/app/blobs/{Digest}", "Bearer " + await rig.TokenAsync())).Status);
        Assert.Equal(2, rig.Upstream.Requests.Count);
    }

    [Fact]
    public async Task An_unreachable_registry_is_unavailable_without_its_address()
    {
        using var rig = new Rig(_ => throw new HttpRequestException($"could not connect to {Real}"));

        var (status, headers, body, _) = await rig.SendAsync("GET", $"/oauth2/token?service={Public}", "Basic dTpw");

        Assert.Equal(503, status);
        NoLeak(headers, body);
    }

    [Fact]
    public async Task Nothing_can_be_deleted_and_other_hosts_are_untouched()
    {
        using var rig = new Rig(_ => Token());
        Assert.Equal(405, (await rig.SendAsync("DELETE", $"/v2/u/app/manifests/{Digest}", "Bearer " + await rig.TokenAsync())).Status);
        Assert.Single(rig.Upstream.Requests);

        await rig.SendAsync("GET", "/v2/", host: "awid.test");
        Assert.True(rig.PassedOn);

        using var off = new Rig(_ => throw new InvalidOperationException(), enabled: false);
        await off.SendAsync("GET", "/v2/");
        Assert.True(off.PassedOn);
    }
}
