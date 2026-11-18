using System.Net;
using System.Net.Http.Json;
using Awid.Deploy;
using Awid.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Deploy;

/// <summary>
/// The Deploy API's view of the Runtime Manager: every way of NOT getting an answer is one exception type (so a delete can never be mistaken for confirmed),
/// 204 and 404 confirm a stop, and every request has its own timeout (a start, which includes the image pull, gets the longer one).
/// </summary>
public sealed class RuntimeClientTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Calls); return respond(request, ct); }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static RuntimeClient Client(Handler handler, Action<DeployOptions>? configure = null)
    {
        var options = new DeployOptions { RuntimeRequestTimeout = TimeSpan.FromMilliseconds(150), RuntimeStartTimeout = TimeSpan.FromSeconds(5) };
        configure?.Invoke(options);
        return new RuntimeClient(new Factory(handler), Options.Create(options), NullLogger<RuntimeClient>.Instance);
    }

    private static Handler Always(HttpStatusCode status, HttpContent? content = null) => new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = content ?? new StringContent("") }));

    private static StartRequest Start() => new()
    {
        DeploymentId = new string('a', 32), DeploymentName = "my-app", ImageRef = "registry.example.com/owner/app@sha256:" + new string('0', 64), OwnerId = "owner",
    };

    // ---- stop -------------------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Stop_204_and_404_both_confirm_the_teardown(HttpStatusCode status)
    {
        await Client(Always(status)).StopAsync("a", default);   // returns normally
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.OK)]            // an unexpected success is not what the Runtime Manager sends; but 2xx is success, so it must NOT throw
    public async Task Stop_error_statuses_are_not_confirmations(HttpStatusCode status)
    {
        var client = Client(Always(status));
        if (status == HttpStatusCode.OK) { await client.StopAsync("a", default); return; }

        var ex = await Assert.ThrowsAsync<RuntimeException>(() => client.StopAsync("a", default));
        Assert.Equal(status, ex.StatusCode);
    }

    [Fact]
    public async Task A_connection_failure_is_a_RuntimeException_not_a_raw_transport_exception()
    {
        var handler = new Handler((_, _) => throw new HttpRequestException("connection refused"));

        var ex = await Assert.ThrowsAsync<RuntimeException>(() => Client(handler).StopAsync("a", default));

        Assert.Null(ex.StatusCode);                                   // no answer at all
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task A_missing_socket_is_a_RuntimeException()
    {
        var handler = new Handler((_, _) => throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));
        await Assert.ThrowsAsync<RuntimeException>(() => Client(handler).StopAsync("a", default));
    }

    [Fact]
    public async Task A_request_that_times_out_is_a_RuntimeException_naming_the_timeout()
    {
        var handler = new Handler(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return new HttpResponseMessage(HttpStatusCode.NoContent); });

        var ex = await Assert.ThrowsAsync<RuntimeException>(() => Client(handler).StopAsync("a", default));

        Assert.Contains("timed out", ex.Message);
    }

    [Fact]
    public async Task The_callers_own_cancellation_is_not_disguised_as_a_runtime_failure()
    {
        var handler = new Handler(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return new HttpResponseMessage(HttpStatusCode.NoContent); });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler, o => o.RuntimeRequestTimeout = TimeSpan.FromSeconds(30)).StopAsync("a", cts.Token));
    }

    // ---- timeouts per request -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_start_gets_the_longer_timeout_than_other_requests()
    {
        var slow = new Handler(async (req, ct) =>
        {
            await Task.Delay(400, ct);   // longer than the 150 ms request timeout, shorter than the 5 s start timeout
            return req.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(new { deploymentId = "a", containerId = "c", publicUrl = "https://x" }) }
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = Client(slow);

        var started = await client.StartAsync(Start(), default);                         // takes 400 ms: fine for a start
        Assert.Equal("c", started.ContainerId);
        await Assert.ThrowsAsync<RuntimeException>(() => client.StopAsync("a", default)); // the same delay is too slow for a stop
    }

    [Fact]
    public void The_shared_http_client_has_no_timeout_of_its_own()
    {
        var program = File.ReadAllText(RepoPath("Awid.Deploy/Program.cs"));
        Assert.Contains("Timeout.InfiniteTimeSpan", program);   // otherwise a 60 s HttpClient timeout would cut a legitimate image pull
    }

    private static string RepoPath(string relative, [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(thisFile)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Awid.slnx"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, relative);
    }

    // ---- start, status, health ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_start_refusal_carries_the_status_and_the_problem_detail()
    {
        var content = new StringContent("""{"title":"x","status":422,"detail":"The image declares VOLUME (/data)."}""", System.Text.Encoding.UTF8, "application/json");

        var ex = await Assert.ThrowsAsync<RuntimeException>(() => Client(Always(HttpStatusCode.UnprocessableEntity, content)).StartAsync(Start(), default));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
        Assert.Equal("The image declares VOLUME (/data).", ex.Detail);
    }

    [Fact]
    public async Task A_refusal_that_is_not_a_problem_document_has_no_detail_and_does_not_throw_on_parsing()
    {
        var ex = await Assert.ThrowsAsync<RuntimeException>(() => Client(Always(HttpStatusCode.InternalServerError, new StringContent("<html>oops</html>"))).StartAsync(Start(), default));
        Assert.Null(ex.Detail);
    }

    [Fact]
    public async Task Status_404_is_null_and_other_failures_are_RuntimeExceptions()
    {
        Assert.Null(await Client(Always(HttpStatusCode.NotFound)).GetStatusAsync("a", default));
        await Assert.ThrowsAsync<RuntimeException>(() => Client(Always(HttpStatusCode.InternalServerError)).GetStatusAsync("a", default));
    }

    // ---- the inventory (Stage 1.4) -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_inventory_returns_the_ids_the_runtime_manager_holds()
    {
        var body = new StringContent("""{"deploymentIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"]}""", System.Text.Encoding.UTF8, "application/json");

        var ids = await Client(Always(HttpStatusCode.OK, body)).ListDeploymentIdsAsync(default);

        Assert.Equal(["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"], ids);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_failed_list_is_a_RuntimeException_never_an_empty_list(HttpStatusCode status)
    {
        await Assert.ThrowsAsync<RuntimeException>(() => Client(Always(status)).ListDeploymentIdsAsync(default));
    }

    [Fact]
    public async Task A_list_with_no_body_or_a_connection_failure_is_a_RuntimeException()
    {
        await Assert.ThrowsAsync<RuntimeException>(() => Client(Always(HttpStatusCode.OK, new StringContent("null", System.Text.Encoding.UTF8, "application/json"))).ListDeploymentIdsAsync(default));
        await Assert.ThrowsAsync<RuntimeException>(() => Client(new Handler((_, _) => throw new HttpRequestException("down"))).ListDeploymentIdsAsync(default));
    }

    [Fact]
    public async Task Availability_is_false_for_every_kind_of_failure_and_never_throws()
    {
        Assert.True(await Client(Always(HttpStatusCode.OK)).IsAvailableAsync(default));
        Assert.False(await Client(Always(HttpStatusCode.ServiceUnavailable)).IsAvailableAsync(default));
        Assert.False(await Client(new Handler((_, _) => throw new HttpRequestException("down"))).IsAvailableAsync(default));
        Assert.False(await Client(new Handler(async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return new HttpResponseMessage(HttpStatusCode.OK); })).IsAvailableAsync(default));
    }
}
