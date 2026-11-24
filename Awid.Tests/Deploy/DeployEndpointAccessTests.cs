using System.Net;
using System.Text.Json;
using Awid.Deploy;
using static Awid.Tests.Deploy.DeployTestData;

namespace Awid.Tests.Deploy;

/// <summary>
/// Who may see what on the Deploy API: the trusted identity headers the Gateway injects (missing or malformed means 401), the per-user isolation of the list,
/// the non-numeric <c>tail</c>, and the startup validation of the Gateway token digest. No database: in-memory fakes behind a real loopback listener.
/// </summary>
public sealed class DeployEndpointAccessTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";

    private static void Seed(DeployApp app, string id = Id, Guid? user = null) => app.Repo.Seed(Row(id, user: user));

    // ---- identity headers ---------------------------------------------------------------------------------------------------------

    public static TheoryData<string, string> Endpoints => new()
    {
        { "GET", "/api/deploy/deployments" },
        { "GET", $"/api/deploy/deployments/{Id}" },
        { "GET", $"/api/deploy/deployments/{Id}/logs?tail=10" },
        { "DELETE", $"/api/deploy/deployments/{Id}" },
    };

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task A_request_with_the_service_token_but_no_identity_header_is_401_and_touches_nothing(string method, string path)
    {
        await using var app = DeployApp.Start();
        Seed(app);

        using var response = await app.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));   // Authorization (service token) only

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(app.Runtime.StopCalls);
        Assert.Empty(app.Runtime.LogCalls);
        Assert.Null(app.Repo.Find(Id)!.StoppedAt);
    }

    [Theory]
    [MemberData(nameof(Endpoints))]
    public async Task A_request_whose_user_id_header_is_not_a_guid_is_401(string method, string path)
    {
        await using var app = DeployApp.Start();
        Seed(app);

        foreach (var bad in new[] { "", "not-a-guid", "22222222-2222-2222-2222-22222222222", "22222222222222222222222222222222zz", "'; drop table deployments;--" })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.TryAddWithoutValidation("X-Awid-User-Id", bad);
            using var response = await app.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        Assert.Empty(app.Runtime.StopCalls);
        Assert.Empty(app.Runtime.LogCalls);
    }

    [Fact]
    public async Task Two_user_id_headers_never_select_the_owner_of_a_deployment()
    {
        await using var app = DeployApp.Start();
        Seed(app);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/deploy/deployments/{Id}");
        request.Headers.TryAddWithoutValidation("X-Awid-User-Id", [DeployApp.UserId.ToString(), Guid.NewGuid().ToString()]);   // joined with a comma: not a guid
        using var response = await app.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- list ownership -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_list_contains_only_the_callers_own_deployments()
    {
        await using var app = DeployApp.Start();
        var other = Guid.NewGuid();
        var otherId = new string('b', 32);
        Seed(app);                       // the default user's
        Seed(app, otherId, other);       // somebody else's

        var mine = await ListIdsAsync(app, user: null);
        var theirs = await ListIdsAsync(app, user: other);
        var stranger = await ListIdsAsync(app, user: Guid.NewGuid());

        Assert.Equal([Id], mine);
        Assert.Equal([otherId], theirs);
        Assert.Empty(stranger);
    }

    private static async Task<List<string>> ListIdsAsync(DeployApp app, Guid? user)
    {
        using var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, "/api/deploy/deployments", user: user));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray().Select(d => d.GetProperty("deploymentId").GetString()!).ToList();
    }

    // ---- logs: tail -----------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("99999999999")]       // beyond int
    [InlineData("0x10")]
    [InlineData("")]                  // present but empty: invalid like any other non-number (only an OMITTED tail means "use the default")
    public async Task A_non_numeric_tail_is_400_and_the_runtime_manager_is_not_asked(string tail)
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.Logs = "line";

        using var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}/logs?tail={tail}"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(app.Runtime.LogCalls);
    }

    [Fact]
    public async Task Logs_the_runtime_manager_does_not_have_are_404()
    {
        await using var app = DeployApp.Start();
        Seed(app);
        app.Runtime.Logs = null;

        using var response = await app.Client.SendAsync(app.Request(HttpMethod.Get, $"/api/deploy/deployments/{Id}/logs"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- startup validation of the Gateway token digest ---------------------------------------------------------------------------

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdefABCDEF0123456789abcdef0123456789abcdef0123456789")]
    public void A_64_hex_character_digest_is_accepted(string digest) =>
        Assert.Null(new DeployOptions { GatewayDeployServiceTokenSha256 = digest }.GatewayDeployServiceTokenSha256Problem());

    [Fact]
    public void A_missing_digest_is_reported_as_required()
    {
        Assert.Equal("is required", new DeployOptions { GatewayDeployServiceTokenSha256 = "" }.GatewayDeployServiceTokenSha256Problem());
        Assert.Equal("is required", new DeployOptions().GatewayDeployServiceTokenSha256Problem());
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]        // 63
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]      // 65
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]        // 64, not hex
    [InlineData(" 123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]        // 64 with a space
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde\n")]       // 64 with a newline (a stray line break in an env file)
    [InlineData("a-raw-token-pasted-instead-of-its-digest-by-mistake-0123456789abcdef")]
    public void A_digest_that_is_not_exactly_64_hex_characters_is_refused(string digest) =>
        Assert.Contains("64 characters", new DeployOptions { GatewayDeployServiceTokenSha256 = digest }.GatewayDeployServiceTokenSha256Problem());

    [Fact]
    public void The_startup_validation_uses_that_check()
    {
        var program = File.ReadAllText(RepoFile("Awid.Deploy/Program.cs"));
        Assert.Contains("o.GatewayDeployServiceTokenSha256Problem() is null", program);
        Assert.Contains("exactly 64 characters", program);
    }

    private static string RepoFile(string relativePath, [System.Runtime.CompilerServices.CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
