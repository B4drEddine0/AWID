using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Services;
using Awid.Deploy;
using Awid.Tests.Deploy;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// The two links between the services, run together with nothing in between replaced by a stand-in:
/// <list type="bullet">
/// <item>Gateway → Deploy API: the real Gateway proxy (session login, CSRF and email gates, identity headers, audit trail, real database) calls the real Deploy API
/// endpoints behind the real <see cref="GatewayTokenAuthFilter"/>.</item>
/// <item>Deploy API → Gateway Core: the real <see cref="CoreApiClient"/> calls the real <c>/api/internal/*</c> endpoints of the same Gateway (real
/// <see cref="Awid.Gateway.ControlPlane.ServiceTokenAuthFilter"/> and real beta entitlements in the database).</item>
/// </list>
/// Only the Deploy API's own database and its Runtime Manager are the in-memory test doubles of <see cref="DeployApp"/>. Everything is on loopback with
/// OS-assigned ports and throw-away random credentials; the two service tokens are different values, so a mix-up between them cannot pass.
/// </summary>
public sealed class GatewayDeployCompositionTests
{
    private static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string RandomSecret(string purpose) => $"test-{purpose}-{Guid.NewGuid():N}";

    /// <summary>A Gateway (PostgreSQL, control plane, proxy and internal API) and a Deploy API wired to each other with matching, throw-away credentials.</summary>
    internal sealed class Stack : IAsyncDisposable
    {
        private readonly string _operatorToken = RandomSecret("operator");

        private Stack(string gatewayToDeploy, string deployToCore)
        {
            GatewayToDeploySecret = gatewayToDeploy;
            DeployToCoreSecret = deployToCore;
        }

        /// <summary>What the Gateway presents to the Deploy API (its digest is what the Deploy API holds).</summary>
        public string GatewayToDeploySecret { get; }

        /// <summary>What the Deploy API presents to the Gateway's internal API (its digest is what the Gateway holds).</summary>
        public string DeployToCoreSecret { get; }

        public DeployApp DeployApi { get; private set; } = null!;

        public ControlPlaneHost Host { get; private set; } = null!;

        public string GatewayAddress => Host.Gateway.BaseUri.GetLeftPart(UriPartial.Authority);

        /// <param name="deployExpectsGatewayToken">The secret whose digest the Deploy API accepts from the Gateway; default: the one the Gateway presents.</param>
        /// <param name="deployPresentsCoreSecret">The secret the Deploy API presents to the Gateway's internal API; default: the one the Gateway accepts.</param>
        /// <param name="freePreview">Sets <c>Gateway:DeployFreePreview:Enabled</c>; left unset (the default, off) when false.</param>
        /// <param name="gatewaySettings">More Gateway settings (for example a payment provider's).</param>
        /// <param name="configureGatewayServices">Test doubles for the Gateway (for example the payment provider's API).</param>
        public static async Task<Stack> StartAsync(string? deployExpectsGatewayToken = null, string? deployPresentsCoreSecret = null, bool freePreview = false,
            IDictionary<string, string?>? gatewaySettings = null, Action<IServiceCollection>? configureGatewayServices = null)
        {
            var stack = new Stack(RandomSecret("gateway-to-deploy"), RandomSecret("deploy-to-core"));
            DeployApp? deploy = null;
            try
            {
                deploy = DeployApp.Start(options =>
                {
                    options.GatewayDeployServiceTokenSha256 = Sha256(deployExpectsGatewayToken ?? stack.GatewayToDeploySecret).ToLowerInvariant();
                    options.DeployCoreServiceSecret = deployPresentsCoreSecret ?? stack.DeployToCoreSecret;
                }, realCoreApi: true);

                var settings = new Dictionary<string, string?>
                {
                    ["Gateway:GatewayDeployServiceTokenSha256"] = Sha256(stack.GatewayToDeploySecret),
                    ["Gateway:GatewayDeployServiceSecret"] = stack.GatewayToDeploySecret,
                    ["Gateway:DeployApiUrl"] = deploy.Address,
                    ["Gateway:DeployServiceTokenSha256"] = Sha256(stack.DeployToCoreSecret),
                    ["Gateway:OperatorTokenSha256"] = Sha256(stack._operatorToken),
                };
                if (freePreview)
                {
                    settings["Gateway:DeployFreePreview:Enabled"] = "true";
                }

                foreach (var (key, value) in gatewaySettings ?? new Dictionary<string, string?>())
                {
                    settings[key] = value;
                }

                stack.Host = await ControlPlaneHost.StartAsync(settings, configureServices: configureGatewayServices);

                // The Gateway's address is only known now (OS-assigned port); the Deploy API reads it at its first call.
                deploy.Options.CoreUrl = stack.GatewayAddress;
                stack.DeployApi = deploy;
                return stack;
            }
            catch
            {
                if (deploy is not null)
                {
                    await deploy.DisposeAsync();
                }

                throw;
            }
        }

        /// <summary>A signed-in, email-verified user. With <paramref name="betaAccess"/> the operator has granted the "deploy" entitlement.</summary>
        public async Task<(ApiClient Client, Guid UserId)> CreateUserAsync(string email, bool betaAccess)
        {
            var client = await Host.CreateUserAsync(email);
            using var me = await client.Http.GetAsync("/api/me");
            me.EnsureSuccessStatusCode();
            var userId = Guid.Parse(JsonDocument.Parse(await me.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);

            if (betaAccess)
            {
                using var operatorHttp = new HttpClient { BaseAddress = Host.Gateway.BaseUri };
                operatorHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _operatorToken);
                operatorHttp.DefaultRequestHeaders.Add("X-Awid-Csrf", "1");
                using var grant = await operatorHttp.PostAsJsonAsync("/api/operator/beta-entitlements", new { userId, product = "deploy" });
                Assert.Equal(HttpStatusCode.Created, grant.StatusCode);
            }

            return (client, userId);
        }

        /// <summary>The operator revokes a user's beta entitlement for Deploy.</summary>
        public async Task RevokeBetaAsync(Guid userId)
        {
            using var operatorHttp = new HttpClient { BaseAddress = Host.Gateway.BaseUri };
            operatorHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _operatorToken);
            operatorHttp.DefaultRequestHeaders.Add("X-Awid-Csrf", "1");
            using var revoke = await operatorHttp.DeleteAsync($"/api/operator/beta-entitlements/{userId}/deploy");
            Assert.True(revoke.IsSuccessStatusCode, $"revoke answered {(int)revoke.StatusCode}");
        }

        /// <summary>A direct call to the Gateway's internal API with the given service token (no session, no proxy).</summary>
        public async Task<HttpResponseMessage> InternalGetAsync(string path, string? bearer)
        {
            using var http = new HttpClient { BaseAddress = Host.Gateway.BaseUri };
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (bearer is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            return await http.SendAsync(request);
        }

        /// <summary>A direct call to the Deploy API with the given service token and identity headers (no Gateway in between).</summary>
        public async Task<HttpResponseMessage> DeployDirectGetAsync(string path, string bearer, Guid userId)
        {
            using var http = new HttpClient { BaseAddress = new Uri(DeployApi.Address) };
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            request.Headers.Add("X-Awid-User-Id", userId.ToString());
            request.Headers.Add("X-Awid-Email", "direct@example.invalid");
            request.Headers.Add("X-Awid-Email-Verified", "true");
            return await http.SendAsync(request);
        }

        /// <summary>
        /// A creation sent straight to the Deploy API as the Gateway sends it (its service token and the caller's identity headers): the Deploy API still asks the real Gateway for
        /// the caller's entitlements. It skips only the Gateway proxy's per-user creation rate limit, so a plan's whole allowance can be used in one test.
        /// </summary>
        public Task<HttpResponseMessage> DeployDirectCreateAsync(Guid userId, object body) => DeployDirectPostAsync(userId, "/api/deploy/deployments", body);

        /// <summary>A POST sent straight to the Deploy API as the Gateway sends it (for example <c>/api/deploy/deployments/{id}/stop</c> or <c>/start</c>).</summary>
        public async Task<HttpResponseMessage> DeployDirectPostAsync(Guid userId, string path, object? body = null)
        {
            using var http = new HttpClient { BaseAddress = new Uri(DeployApi.Address) };
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GatewayToDeploySecret);
            request.Headers.Add("X-Awid-User-Id", userId.ToString());
            request.Headers.Add("X-Awid-Email", "direct@example.invalid");
            request.Headers.Add("X-Awid-Email-Verified", "true");
            return await http.SendAsync(request);
        }

        public async Task<List<string>> DeployAuditTypesAsync()
        {
            await using var scope = Host.Gateway.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AwidDbContext>();
            return await db.AuditEvents.Where(a => a.Type.StartsWith("deploy.")).OrderBy(a => a.CreatedAt).Select(a => a.Type).ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Host.DisposeAsync();   // the Gateway (and its database) first: it is the caller of the Deploy API
            }
            finally
            {
                await DeployApi.DisposeAsync();
            }
        }
    }

    /// <summary>A request above the beta limits (256 MB, 0.5 CPU, 512 MB disk), so that what the Deploy API stores shows which numbers the Gateway really answered with.</summary>
    internal static object CreateBody(string name, Guid owner) => new
    {
        name,
        imageRef = $"{DeployApp.AcrHost}/{owner:D}/app@sha256:{new string('a', 64)}",
        port = 8080,
        memoryMb = 512,
        cpuCores = 1.0,
        diskMb = 1024,
        healthCheckPath = "/health",
    };

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    // ---- Link 1 (Gateway → Deploy API) with a valid service token ---------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_beta_user_lists_creates_gets_and_deletes_a_deployment_through_the_real_gateway_and_deploy_api()
    {
        await using var stack = await Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("lifecycle@example.com", betaAccess: true);
        using var _ = user;

        using (var empty = await user.Http.GetAsync("/api/deploy/deployments"))
        {
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.Equal(JsonValueKind.Array, (await JsonAsync(empty)).ValueKind);
            Assert.Equal(0, (await JsonAsync(empty)).GetArrayLength());
        }

        string deploymentId;
        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", CreateBody("composed-app", userId)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var body = await JsonAsync(created);
            deploymentId = body.GetProperty("deploymentId").GetString()!;
            Assert.Matches("^[0-9a-f]{32}$", deploymentId);
            Assert.Equal("composed-app", body.GetProperty("name").GetString());
            Assert.Equal("starting", body.GetProperty("status").GetString());
            Assert.Equal("https://composed-app.awid.tech", body.GetProperty("publicUrl").GetString());
        }

        // Identity propagation: the Deploy API acted for the user the Gateway authenticated, not for anything the client could send.
        var row = Assert.Single(stack.DeployApi.Repo.All);
        Assert.Equal(deploymentId, row.DeploymentId);
        Assert.Equal(userId, row.UserId);
        var start = Assert.Single(stack.DeployApi.Runtime.StartCalls);
        Assert.Equal(userId.ToString("D"), start.OwnerId);

        // Entitlements: the limits come from the Gateway's real beta entitlement (256 MB, 0.5 CPU, 512 MB), not from the request or a canned answer.
        Assert.Equal(256, row.MemoryMb);
        Assert.Equal(0.5, row.CpuCores);
        Assert.Equal(512, row.DiskMb);
        Assert.Equal(256, start.MemoryMb);

        using (var list = await user.Http.GetAsync("/api/deploy/deployments"))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var item = Assert.Single((await JsonAsync(list)).EnumerateArray());
            Assert.Equal(deploymentId, item.GetProperty("deploymentId").GetString());
            Assert.Equal("composed-app", item.GetProperty("name").GetString());
        }

        using (var one = await user.Http.GetAsync($"/api/deploy/deployments/{deploymentId}"))
        {
            Assert.Equal(HttpStatusCode.OK, one.StatusCode);
            Assert.Equal("composed-app", (await JsonAsync(one)).GetProperty("name").GetString());
        }

        using (var deleted = await user.Http.DeleteAsync($"/api/deploy/deployments/{deploymentId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Equal(string.Empty, await deleted.Content.ReadAsStringAsync());
        }

        Assert.Equal([deploymentId], stack.DeployApi.Runtime.StopCalls);
        using (var after = await user.Http.GetAsync("/api/deploy/deployments"))
        {
            Assert.Equal(0, (await JsonAsync(after)).GetArrayLength());
        }

        Assert.Equal([AuditTypes.DeployCreated, AuditTypes.DeployDeleted], await stack.DeployAuditTypesAsync());
    }

    [PostgresFact]
    public async Task One_users_deployment_is_invisible_to_another_even_when_the_other_forges_the_identity_headers()
    {
        await using var stack = await Stack.StartAsync();
        var (owner, ownerId) = await stack.CreateUserAsync("owner@example.com", betaAccess: true);
        var (other, otherId) = await stack.CreateUserAsync("other@example.com", betaAccess: true);
        using var _o = owner;
        using var _x = other;

        string deploymentId;
        using (var created = await owner.Http.PostAsJsonAsync("/api/deploy/deployments", CreateBody("private-app", ownerId)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            deploymentId = (await JsonAsync(created)).GetProperty("deploymentId").GetString()!;
        }

        // The other user claims to be the owner in every header the Deploy API trusts; the Gateway replaces them with the real identity.
        using var forged = new HttpRequestMessage(HttpMethod.Get, $"/api/deploy/deployments/{deploymentId}");
        forged.Headers.TryAddWithoutValidation("X-Awid-User-Id", ownerId.ToString());
        forged.Headers.TryAddWithoutValidation("X-Awid-Email", "owner@example.com");
        forged.Headers.TryAddWithoutValidation("X-Awid-Email-Verified", "true");
        using (var response = await other.Http.SendAsync(forged))
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using (var theirList = await other.Http.GetAsync("/api/deploy/deployments"))
        {
            Assert.Equal(0, (await JsonAsync(theirList)).GetArrayLength());
        }

        using (var theirDelete = await other.Http.DeleteAsync($"/api/deploy/deployments/{deploymentId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, theirDelete.StatusCode);
        }

        Assert.Empty(stack.DeployApi.Runtime.StopCalls);
        Assert.Equal(ownerId, Assert.Single(stack.DeployApi.Repo.All).UserId);
        Assert.NotEqual(ownerId, otherId);
    }

    // ---- Link 1 with a wrong service token ----------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task A_gateway_service_token_the_deploy_api_does_not_accept_is_rejected_with_401_and_changes_nothing()
    {
        var deployAccepts = RandomSecret("some-other-gateway-token");
        await using var stack = await Stack.StartAsync(deployExpectsGatewayToken: deployAccepts);
        var (user, userId) = await stack.CreateUserAsync("wrongtoken@example.com", betaAccess: true);
        using var _ = user;

        using (var list = await user.Http.GetAsync("/api/deploy/deployments"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
            await AssertNoSecretsAsync(list, stack, deployAccepts);
        }

        using (var create = await user.Http.PostAsJsonAsync("/api/deploy/deployments", CreateBody("rejected-app", userId)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
            await AssertNoSecretsAsync(create, stack, deployAccepts);
        }

        Assert.Empty(stack.DeployApi.Repo.All);
        Assert.Empty(stack.DeployApi.Runtime.StartCalls);
        Assert.Empty(await stack.DeployAuditTypesAsync());
    }

    private static async Task AssertNoSecretsAsync(HttpResponseMessage response, Stack stack, params string[] others)
    {
        var text = await response.Content.ReadAsStringAsync() + string.Join(' ', response.Headers.Select(h => string.Join(' ', h.Value)));
        foreach (var secret in new[] { stack.GatewayToDeploySecret, stack.DeployToCoreSecret }.Concat(others))
        {
            Assert.DoesNotContain(secret, text);
        }
    }

    // ---- Link 2 (Deploy API → Gateway Core) --------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task The_real_entitlements_answer_has_the_shape_the_deploy_api_reads_and_a_user_without_beta_access_is_refused()
    {
        await using var stack = await Stack.StartAsync();
        var (betaUser, betaId) = await stack.CreateUserAsync("beta@example.com", betaAccess: true);
        var (plainUser, plainId) = await stack.CreateUserAsync("plain@example.com", betaAccess: false);
        using var _b = betaUser;
        using var _p = plainUser;

        // What the Gateway answers, on the wire.
        using (var raw = await stack.InternalGetAsync($"/api/internal/users/{betaId}/entitlements", stack.DeployToCoreSecret))
        {
            Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
            var body = await JsonAsync(raw);
            Assert.Equal(betaId.ToString(), body.GetProperty("userId").GetString());
            var deploy = body.GetProperty("deploy");
            Assert.Equal(2, deploy.GetProperty("maxDeployments").GetInt32());          // the older single count, for an older Deploy API
            Assert.Equal(2, deploy.GetProperty("maxActiveDeployments").GetInt32());    // beta: both deployments may run (its allowance before stop/start existed)
            Assert.Equal(2, deploy.GetProperty("maxSavedProjects").GetInt32());
            Assert.Equal(256, deploy.GetProperty("maxMemoryMb").GetInt32());
            Assert.Equal(0.5, deploy.GetProperty("maxCpuCores").GetDouble());
            Assert.Equal(512, deploy.GetProperty("maxDiskMb").GetInt32());
        }

        using (var raw = await stack.InternalGetAsync($"/api/internal/users/{plainId}/entitlements", stack.DeployToCoreSecret))
        {
            Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
            Assert.Equal(JsonValueKind.Null, (await JsonAsync(raw)).GetProperty("deploy").ValueKind);
        }

        // What the Deploy API's own client makes of it (the same class the endpoints use, over a real HTTP connection to the real Gateway).
        await using (var scope = stack.DeployApi.App.Services.CreateAsyncScope())
        {
            var core = scope.ServiceProvider.GetRequiredService<CoreApiClient>();
            var entitlements = await core.GetEntitlementsAsync(betaId, CancellationToken.None);
            Assert.Equal(new DeployEntitlements { MaxDeployments = 2, MaxMemoryMb = 256, MaxCpuCores = 0.5, MaxDiskMb = 512, MaxActiveDeployments = 2, MaxSavedProjects = 2, MaxCustomDomains = 0 }, entitlements);
            Assert.Null(await core.GetEntitlementsAsync(plainId, CancellationToken.None));
            // An unknown user is not an entitlement decision (the Gateway answers 404, as it does when its internal API is off): a lookup error, never "no access".
            Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<CoreApiException>(() => core.GetEntitlementsAsync(Guid.NewGuid(), CancellationToken.None))).StatusCode);
        }

        // End to end: the refusal the user sees comes from the Gateway's real answer.
        using (var refused = await plainUser.Http.PostAsJsonAsync("/api/deploy/deployments", CreateBody("no-beta-app", plainId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("Beta access required", (await JsonAsync(refused)).GetProperty("title").GetString());
        }

        Assert.Empty(stack.DeployApi.Repo.All);
        Assert.Empty(stack.DeployApi.Runtime.StartCalls);
    }

    // ---- the free preview, end to end -----------------------------------------------------------------------------------------------------

    [PostgresFact]
    public async Task With_the_free_preview_on_a_verified_account_with_no_grant_creates_a_deployment_at_the_preview_limits()
    {
        await using var stack = await Stack.StartAsync(freePreview: true);
        var (user, userId) = await stack.CreateUserAsync("preview-user@example.com", betaAccess: false);   // verified, and the operator granted nothing
        using var _ = user;

        using (var created = await user.Http.PostAsJsonAsync("/api/deploy/deployments", CreateBody("preview-app", userId)))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        // The Deploy API enforced what the Gateway's real answer said: the Free plan's 256 MB, 0.1 CPU and 512 MB disk, not what the request asked for.
        var row = Assert.Single(stack.DeployApi.Repo.All);
        Assert.Equal(userId, row.UserId);
        Assert.Equal((256, 0.1, 512), (row.MemoryMb, row.CpuCores, row.DiskMb));
        Assert.Single(stack.DeployApi.Runtime.StartCalls);
    }

    [PostgresFact]
    public async Task With_the_free_preview_on_a_revoked_beta_account_is_still_refused_and_nothing_is_started()
    {
        await using var stack = await Stack.StartAsync(freePreview: true);
        var (user, userId) = await stack.CreateUserAsync("revoked-preview@example.com", betaAccess: true);
        using var _ = user;
        await stack.RevokeBetaAsync(userId);

        using (var refused = await user.Http.PostAsJsonAsync("/api/deploy/deployments", CreateBody("revoked-app", userId)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("Beta access required", (await JsonAsync(refused)).GetProperty("title").GetString());
        }

        Assert.Empty(stack.DeployApi.Repo.All);
        Assert.Empty(stack.DeployApi.Runtime.StartCalls);
    }

    [PostgresFact]
    public async Task A_deploy_to_core_token_the_gateway_does_not_accept_is_refused_by_the_gateway_and_the_deploy_api_fails_closed()
    {
        await using var stack = await Stack.StartAsync(deployPresentsCoreSecret: RandomSecret("not-the-core-token"));
        var (user, userId) = await stack.CreateUserAsync("wrongcore@example.com", betaAccess: true);
        using var _ = user;

        // The Gateway's side of the contract: the wrong token is a 401 and the entitlement is not disclosed.
        using (var raw = await stack.InternalGetAsync($"/api/internal/users/{userId}/entitlements", RandomSecret("not-the-core-token")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, raw.StatusCode);
            Assert.DoesNotContain("maxDeployments", await raw.Content.ReadAsStringAsync());
        }

        // The Deploy API's side: it cannot learn the entitlement, so it admits nobody (a user who does have beta access is still refused, nothing is started) - and it says WHY.
        await using (var scope = stack.DeployApi.App.Services.CreateAsyncScope())
        {
            var failure = await Assert.ThrowsAsync<CoreApiException>(() => scope.ServiceProvider.GetRequiredService<CoreApiClient>().GetEntitlementsAsync(userId, CancellationToken.None));
            Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
            Assert.Contains("Deploy:DeployCoreServiceSecret", failure.Message);
        }

        // What the USER sees: not "Beta access required" (they have it) but a platform problem, which is what the 2026-11-20 production incident looked like from the wrong side.
        using (var create = await user.Http.PostAsJsonAsync("/api/deploy/deployments", CreateBody("failclosed-app", userId)))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, create.StatusCode);
            var body = await JsonAsync(create);
            Assert.Equal("Access could not be checked", body.GetProperty("title").GetString());
            Assert.Contains("not of your account", body.GetProperty("detail").GetString());
        }

        Assert.Empty(stack.DeployApi.Repo.All);
        Assert.Empty(stack.DeployApi.Runtime.StartCalls);
    }

    [PostgresFact]
    public async Task The_two_service_tokens_are_independent_neither_opens_the_other_services_api()
    {
        await using var stack = await Stack.StartAsync();
        var (user, userId) = await stack.CreateUserAsync("independent@example.com", betaAccess: true);
        using var _ = user;
        Assert.NotEqual(stack.GatewayToDeploySecret, stack.DeployToCoreSecret);

        // Each token opens its own door ...
        using (var ok = await stack.InternalGetAsync($"/api/internal/users/{userId}/entitlements", stack.DeployToCoreSecret))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using (var ok = await stack.DeployDirectGetAsync("/api/deploy/deployments", stack.GatewayToDeploySecret, userId))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        // ... and not the other one.
        using (var denied = await stack.InternalGetAsync($"/api/internal/users/{userId}/entitlements", stack.GatewayToDeploySecret))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        using (var denied = await stack.DeployDirectGetAsync("/api/deploy/deployments", stack.DeployToCoreSecret, userId))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        using (var denied = await stack.InternalGetAsync($"/api/internal/users/{userId}/entitlements", bearer: null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
    }
}
