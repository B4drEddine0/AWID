using System.Net;
using System.Text;
using System.Text.Json;
using Awid.Deploy;
using Awid.Runtime;
using Awid.Tests.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Deploy;

/// <summary>The Deploy API's client for <c>PUT /deployments/{id}</c>: what it sends, and how it reports what the Runtime Manager says about a failed replacement.</summary>
public sealed class RuntimeClientReplaceTests
{
    private sealed class Stub(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return answer(request, body);
        }
    }

    private static RuntimeClient Client(Stub stub) =>
        new(new HandlerFactory(stub), Options.Create(new DeployOptions()), NullLogger<RuntimeClient>.Instance);

    private static StartRequest Request() => new()
    {
        DeploymentId = Rig.A, DeploymentName = "my-app", ImageRef = Rig.Image(), OwnerId = Rig.Owner, Port = 9090, MemoryMb = 384,
        EnvVars = new Dictionary<string, string> { ["MODE"] = "new" },
    };

    private static HttpResponseMessage Problem(HttpStatusCode status, string detail, string? rolledBack)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent($"{{\"detail\":\"{detail}\"}}", Encoding.UTF8, "application/problem+json") };
        if (rolledBack is not null) response.Headers.Add("X-Awid-Rolled-Back", rolledBack);
        return response;
    }

    [Fact]
    public async Task A_replacement_is_a_PUT_of_the_start_request_to_the_deployments_own_path_and_its_answer_is_the_start_response()
    {
        var stub = new Stub((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"deploymentId\":\"" + Rig.A + "\",\"containerId\":\"c9\",\"publicUrl\":\"https://my-app.awid.tech\",\"appliedMemoryMb\":384,\"appliedCpuCores\":0.25,\"appliedDiskMb\":512,\"appliedPidsLimit\":128}", Encoding.UTF8, "application/json"),
        });

        var response = await Client(stub).ReplaceAsync(Request(), default);

        var sent = Assert.Single(stub.Requests);
        Assert.Equal((HttpMethod.Put, $"/deployments/{Rig.A}"), (sent.Method, sent.Path));
        var body = JsonDocument.Parse(sent.Body).RootElement;
        Assert.Equal((Rig.A, "my-app", 9090, "new"), (body.GetProperty("deploymentId").GetString(), body.GetProperty("deploymentName").GetString(), body.GetProperty("port").GetInt32(), body.GetProperty("envVars").GetProperty("MODE").GetString()));
        Assert.Equal(("c9", 384), (response.ContainerId, response.AppliedMemoryMb));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, null)]
    public async Task A_failed_replacement_carries_what_the_runtime_manager_says_about_the_rollback(string? header, bool? expected)
    {
        var stub = new Stub((_, _) => Problem(HttpStatusCode.BadGateway, "pull failed", header));

        var ex = await Assert.ThrowsAsync<RuntimeException>(() => Client(stub).ReplaceAsync(Request(), default));

        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
        Assert.Equal("pull failed", ex.Detail);
        Assert.Equal(expected, ex.RolledBack);                                                  // null: nothing was changed; true: restored; false: could not be restored
    }

    [Fact]
    public async Task No_answer_at_all_is_a_runtime_exception_that_says_nothing_about_what_happened()
    {
        var stub = new Stub((_, _) => throw new HttpRequestException("connection reset"));

        var ex = await Assert.ThrowsAsync<RuntimeException>(() => Client(stub).ReplaceAsync(Request(), default));

        Assert.Null(ex.StatusCode);
        Assert.Null(ex.RolledBack);                                                             // unknown, not "nothing changed": the caller must not assume
    }
}
