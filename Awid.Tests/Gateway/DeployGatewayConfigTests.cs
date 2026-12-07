using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Awid.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Awid.Tests.Gateway;

/// <summary>
/// The Gateway's side of the two AWID Deploy service tokens: startup validation of the Gateway → Deploy settings, and the repository
/// files that carry the settings into the Gateway container (deploy/docker-compose.yml, deploy/.env.example) and keep raw secrets out of the Deploy VM templates.
/// </summary>
public sealed class DeployGatewayConfigTests
{
    private const string Secret = "not-a-real-secret-for-tests";

    /// <summary>The digest that matches <see cref="Secret"/>: the Gateway refuses to start when the two do not belong together.</summary>
    private static readonly string Digest = Sha256(Secret).ToLowerInvariant();

    private static string Sha256(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private static Dictionary<string, string?> Settings(string? digest, string? secret, string? url, string? coreDigest = null)
    {
        var s = new Dictionary<string, string?>();
        if (digest is not null) s["Gateway:GatewayDeployServiceTokenSha256"] = digest;
        if (secret is not null) s["Gateway:GatewayDeployServiceSecret"] = secret;
        if (url is not null) s["Gateway:DeployApiUrl"] = url;
        if (coreDigest is not null) s["Gateway:DeployServiceTokenSha256"] = coreDigest;
        return s;
    }

    private static async Task AssertStarts(Dictionary<string, string?> overrides)
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(overrides));
    }

    private static async Task AssertRefusesToStart(Dictionary<string, string?> overrides, string messagePart)
    {
        var e = await Assert.ThrowsAsync<OptionsValidationException>(() => GatewayHost.StartAsync(TestTokens.GatewaySettings(overrides)));
        Assert.Contains(messagePart, e.Message);
    }

    // ---- Gateway -> Deploy validation --------------------------------------------------------------------

    [Fact]
    public Task Https_url_with_digest_and_raw_secret_starts() => AssertStarts(Settings(Digest, Secret, "https://deploy.example.test"));

    [Fact]
    public Task An_upper_case_digest_that_matches_the_secret_starts() => AssertStarts(Settings(Sha256(Secret).ToUpperInvariant(), Secret, "https://deploy.example.test"));

    [Fact]
    public async Task A_secret_that_does_not_match_the_digest_refuses_to_start_without_printing_either_value()
    {
        var wrongDigest = Sha256("some-other-secret").ToLowerInvariant();
        var e = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            GatewayHost.StartAsync(TestTokens.GatewaySettings(Settings(wrongDigest, Secret, "https://deploy.example.test"))));

        Assert.Contains("does not match", e.Message);
        Assert.Contains("GatewayDeployServiceSecret", e.Message);
        Assert.DoesNotContain(Secret, e.Message);
        Assert.DoesNotContain(wrongDigest, e.Message);
    }

    [Fact]
    public async Task A_malformed_digest_is_reported_as_malformed_not_also_as_a_mismatch()
    {
        var e = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            GatewayHost.StartAsync(TestTokens.GatewaySettings(Settings("abc", Secret, "https://deploy.example.test"))));

        Assert.Contains("64 characters", e.Message);
        Assert.DoesNotContain("does not match", e.Message);
    }

    [Fact]
    public Task Plain_http_is_accepted_for_a_loopback_host_only_for_local_tests() => AssertStarts(Settings(Digest, Secret, "http://localhost:19999"));

    [Fact]
    public Task The_integration_is_off_when_the_digest_is_unset_even_if_other_settings_are_present() =>
        AssertStarts(Settings(null, Secret, "http://deploy.example.test"));   // no digest: nothing is validated, the proxy answers 404

    [Fact]
    public Task Digest_without_the_raw_secret_refuses_to_start() =>
        AssertRefusesToStart(Settings(Digest, null, "https://deploy.example.test"), "GatewayDeployServiceSecret");

    [Fact]
    public Task Digest_with_an_empty_raw_secret_refuses_to_start() =>
        AssertRefusesToStart(Settings(Digest, "", "https://deploy.example.test"), "GatewayDeployServiceSecret");

    [Theory]
    [InlineData("abc")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]       // 63
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]     // 65
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]      // 64, not hex
    public Task A_digest_that_is_not_64_hex_characters_refuses_to_start(string digest) =>
        AssertRefusesToStart(Settings(digest, Secret, "https://deploy.example.test"), "GatewayDeployServiceTokenSha256");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("deploy.example.test")]              // not absolute
    [InlineData("/api/deploy")]                      // relative
    [InlineData("http://deploy.example.test")]       // http on a non-loopback host: the token would cross the network in clear text
    [InlineData("ftp://deploy.example.test")]
    public Task A_missing_relative_or_non_https_url_refuses_to_start(string? url) =>
        AssertRefusesToStart(Settings(Digest, Secret, url), "DeployApiUrl");

    // ---- Deploy -> Core stays independent ------------------------------------------------------------------

    [Fact]
    public Task The_deploy_to_core_digest_alone_starts_without_any_gateway_to_deploy_setting() =>
        AssertStarts(Settings(null, null, null, coreDigest: Digest));

    [Fact]
    public Task The_deploy_to_core_digest_needs_no_secret_or_url_next_to_it() =>
        AssertStarts(Settings(null, null, null, coreDigest: new string('b', 64)));

    [Fact]
    public Task An_invalid_deploy_to_core_digest_refuses_to_start_even_with_valid_gateway_to_deploy_settings() =>
        AssertRefusesToStart(Settings(Digest, Secret, "https://deploy.example.test", coreDigest: "not-hex"), "DeployServiceTokenSha256");

    // ---- repository files ----------------------------------------------------------------------------------

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));

    private static string Read(string relativePath) => File.ReadAllText(RepoFile(relativePath)).Replace("\r\n", "\n");

    private static readonly (string Setting, string Variable)[] Forwarded =
    [
        ("Gateway__GatewayDeployServiceSecret", "GATEWAY_DEPLOY_SERVICE_SECRET"),
        ("Gateway__GatewayDeployServiceTokenSha256", "GATEWAY_DEPLOY_SERVICE_TOKEN_SHA256"),
        ("Gateway__DeployApiUrl", "DEPLOY_API_URL"),
        ("Gateway__DeployServiceTokenSha256", "DEPLOY_SERVICE_TOKEN_SHA256"),
    ];

    [Fact]
    public void Compose_forwards_all_four_deploy_settings_to_the_gateway_with_empty_defaults()
    {
        var lines = Read("deploy/docker-compose.yml").Split('\n');
        var start = Array.FindIndex(lines, l => l == "  gateway:");
        Assert.True(start >= 0);
        var end = Array.FindIndex(lines, start + 1, l => l.Length > 0 && !l.StartsWith("   ", StringComparison.Ordinal));
        var gateway = string.Join('\n', lines[start..end]);

        foreach (var (setting, variable) in Forwarded)
            Assert.Matches($@"(?m)^\s+{setting}: \$\{{{variable}:-\}}\s*$", gateway);   // value comes from deploy/.env, empty (integration off) when unset
    }

    [Fact]
    public void Env_example_describes_the_four_settings_and_contains_no_value()
    {
        var example = Read("deploy/.env.example");
        foreach (var (_, variable) in Forwarded)
        {
            Assert.Matches($@"(?m)^# {variable}=\s*(#.*)?$", example);   // documented, commented out, nothing after the "=" but an explanation
        }
    }

    [Fact]
    public void Compose_forwards_the_free_preview_switch_to_the_gateway_and_it_defaults_to_false()
    {
        var lines = Read("deploy/docker-compose.yml").Split('\n');
        var start = Array.FindIndex(lines, l => l == "  gateway:");
        Assert.True(start >= 0);
        var end = Array.FindIndex(lines, start + 1, l => l.Length > 0 && !l.StartsWith("   ", StringComparison.Ordinal));
        var gateway = string.Join('\n', lines[start..end]);

        Assert.Matches(@"(?m)^\s+Gateway__DeployFreePreview__Enabled: \$\{DEPLOY_FREE_PREVIEW_ENABLED:-false\}\s*$", gateway);   // off unless deploy/.env says otherwise
    }

    [Fact]
    public void No_environment_example_turns_the_former_free_preview_on_and_the_docs_say_it_is_ignored()
    {
        foreach (var file in new[] { "deploy/.env.example", "deploy/.env.staging.example", "deploy-vm/.env.example" })
            Assert.DoesNotMatch(@"(?m)^\s*#?\s*DEPLOY_FREE_PREVIEW_ENABLED=\s*true", Read(file));   // not even as a commented-out suggestion

        Assert.Matches(@"(?m)^# DEPLOY_FREE_PREVIEW_ENABLED is obsolete and ignored\b", Read("deploy/.env.example"));   // documented as obsolete

        var doc = Read("docs/deployment.md");
        Assert.Contains("Gateway__DeployFreePreview__Enabled", doc);
        Assert.Contains("**obsolete and ignored**", doc);
        Assert.Contains("### Who may use AWID Deploy", doc);                      // the paid-only rule is documented
    }

    [Fact]
    public void Deploy_vm_env_example_holds_no_service_token_or_registry_secret_and_says_where_each_credential_lives()
    {
        var example = Read("deploy-vm/.env.example");

        // The obsolete raw-token variables, not their _SHA256 digest counterparts (which the template names to say where the digests go).
        foreach (var obsolete in new[] { "GATEWAY_DEPLOY_SERVICE_TOKEN", "DEPLOY_CORE_SERVICE_TOKEN" })
            Assert.DoesNotMatch($@"{obsolete}(?!_SHA256)", example);
        foreach (var obsolete in new[] { "ACR_PASSWORD", "ACR_USERNAME", "echo -n <token>" })
            Assert.DoesNotContain(obsolete, example);

        // The only secret-looking assignments left are the compose stack's own (database password, Caddy's DNS token), both empty.
        foreach (Match m in Regex.Matches(example, @"^([A-Z][A-Z0-9_]*(PASSWORD|TOKEN|SECRET)[A-Z0-9_]*)=", RegexOptions.Multiline))
            Assert.Contains(m.Groups[1].Value, new[] { "POSTGRES_PASSWORD", "CLOUDFLARE_API_TOKEN" });

        Assert.Contains("deploy-core-service-secret", example);
        Assert.Contains("Deploy__GatewayDeployServiceTokenSha256", example);
        Assert.Contains("GATEWAY_DEPLOY_SERVICE_SECRET", example);
        Assert.Contains("DEPLOY_SERVICE_TOKEN_SHA256", example);
    }

    [Fact]
    public void Token_generation_recipe_in_the_docs_is_safe_to_run_twice_and_without_a_trailing_newline()
    {
        var doc = Read("docs/deployment.md");
        var recipe = doc[doc.IndexOf("### AWID Deploy integration (optional)", StringComparison.Ordinal)..];

        Assert.Contains("grep -q '^GATEWAY_DEPLOY_SERVICE_SECRET=.'", recipe);       // an existing secret is never duplicated
        Assert.Contains("tail -c1", recipe);                                         // a missing trailing newline is added before appending
        Assert.DoesNotContain("all three", recipe);                                  // only the digest enables the integration
        Assert.Contains("is what enables the integration", recipe);
    }

    [Fact]
    public void Architecture_doc_uses_the_real_deploy_to_core_configuration_names()
    {
        var doc = Read("docs/deploy-architecture.md");
        Assert.DoesNotContain("Deploy:ServiceToken", doc);
        Assert.Contains("Deploy__DeployCoreServiceSecret", doc);
        Assert.Contains("Gateway:GatewayDeployServiceSecret", doc);
    }
}
