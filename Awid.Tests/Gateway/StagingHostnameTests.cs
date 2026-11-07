using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Awid.Contracts;
using Awid.Gateway;
using Awid.Gateway.Tunnels;
using Awid.Tests.Cli;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// The staging setup (deploy/Caddyfile.staging, docs/staging.md) serves an IP-embedding PublicDomain such as
/// 203-0-113-10.sslip.io with certificates for a few fixed tunnel subdomains only.
/// </summary>
public sealed class StagingHostnameTests
{
    private const string StagingDomain = "203-0-113-10.sslip.io";

    [Theory]
    [InlineData("demo.203-0-113-10.sslip.io", "demo")]
    [InlineData("DEMO.203-0-113-10.SSLIP.IO", "demo")]
    [InlineData("test.203-0-113-10.sslip.io", "test")]
    public void Fixed_staging_hosts_resolve_to_their_tunnel(string host, string expected)
    {
        Assert.True(Subdomains.TryExtract(host, StagingDomain, out var subdomain));
        Assert.Equal(expected, subdomain);
    }

    [Theory]
    [InlineData("203-0-113-10.sslip.io")]         // the gateway itself: dashboard, API, /tunnel
    [InlineData("a.demo.203-0-113-10.sslip.io")]  // nested labels are never tunnels
    [InlineData("demo.203.0.113.10.sslip.io")]    // dot notation is a different name than the dashed PublicDomain
    [InlineData("demo.198-51-100-7.sslip.io")]    // another IP's name
    public void Other_hosts_are_not_tunnel_hosts(string host)
    {
        Assert.False(Subdomains.TryExtract(host, StagingDomain, out _));
    }

    [Theory]
    [InlineData("demo")]
    [InlineData("test")]
    public async Task Staging_domain_routes_fixed_subdomains_and_serves_the_gateway_on_the_bare_name(string name)
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:PublicDomain"] = StagingDomain,
            ["Gateway:PublicScheme"] = "https",
        }));
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await RunningTunnel.StartAsync(gateway, local.Origin, subdomain: name);
        Assert.Equal($"https://{name}.{StagingDomain}", tunnel.Registration.PublicUrl);

        using var http = new HttpClient { BaseAddress = gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };

        using (var response = await tunnel.SendAsync(http, new HttpRequestMessage(HttpMethod.Get, "/echo/x"), $"{name}.{StagingDomain}"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal($"{name}.{StagingDomain}", json.RootElement.GetProperty("headers").GetProperty("X-Forwarded-Host").GetString());
        }

        using (var response = await tunnel.SendAsync(http, new HttpRequestMessage(HttpMethod.Get, "/health"), StagingDomain))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("Awid.Gateway", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_fixed_hostname_without_a_tunnel_gets_a_gateway_404()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:PublicDomain"] = StagingDomain,
        }));
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = $"test.{StagingDomain}";
        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("tunnel_not_found", response.Headers.GetValues("X-Awid-Error").Single());
    }

    [Theory]
    [InlineData("k3j9x2m7q1z8.awid.dev", "k3j9x2m7q1z8")]
    [InlineData("demo.awid.dev", "demo")]
    public void Awid_dev_hosts_resolve_to_their_tunnel(string host, string expected)
    {
        Assert.True(Subdomains.TryExtract(host, AwidDomain, out var subdomain));
        Assert.Equal(expected, subdomain);
    }

    [Theory]
    [InlineData("awid.dev")]                     // the gateway itself
    [InlineData("a.b.awid.dev")]                 // not covered by *.awid.dev, never a tunnel
    [InlineData("203-0-113-10.sslip.io")]        // the sslip.io names reach the gateway's own endpoints only
    [InlineData("demo.203-0-113-10.sslip.io")]
    public void With_awid_dev_as_public_domain_other_hosts_are_not_tunnel_hosts(string host)
    {
        Assert.False(Subdomains.TryExtract(host, AwidDomain, out _));
    }

    [Fact]
    public async Task Awid_dev_routes_random_subdomains_and_the_sslip_name_still_serves_the_gateway()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:PublicDomain"] = AwidDomain,
            ["Gateway:PublicScheme"] = "https",
            // In staging, Caddy also proxies the sslip.io IP-embedding name to this gateway;
            // declare it so HostValidationMiddleware accepts requests arriving with that Host.
            ["Gateway:AltDomains:0"] = StagingDomain,
        }));
        await using var local = await LocalApp.StartAsync();
        await using var tunnel = await RunningTunnel.StartAsync(gateway, local.Origin);
        var host = $"{tunnel.Registration.Subdomain}.{AwidDomain}";
        Assert.Equal($"https://{host}", tunnel.Registration.PublicUrl);

        using var http = new HttpClient { BaseAddress = gateway.BaseUri, Timeout = TimeSpan.FromSeconds(30) };
        using (var response = await tunnel.SendAsync(http, new HttpRequestMessage(HttpMethod.Get, "/echo/x"), host))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var response = await tunnel.SendAsync(http, new HttpRequestMessage(HttpMethod.Get, "/health"), StagingDomain))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("Awid.Gateway", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public void Staging_caddyfile_has_exactly_the_sslip_and_awid_hostname_groups_without_on_demand_tls()
    {
        var directives = Directives("deploy/Caddyfile.staging");
        Assert.DoesNotContain("on_demand", directives);

        // No global options block, so no global acme_ca, acme_dns or email that could change either group.
        var blocks = TopLevelBlocks(directives);
        Assert.DoesNotContain(blocks, block => block.Address.Length == 0);
        Assert.Equal(["(gateway)", SslipSite, AwidSite], blocks.Select(block => block.Address));

        var labels = Regex.Matches(SslipSite, @"([a-z0-9-]+)\.\{\$SSLIP_DOMAIN\}").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(["demo", "test"], labels);
        var reserved = new GatewayOptions().ReservedSubdomains;
        Assert.All(labels, label =>
        {
            Assert.True(SubdomainName.IsValid(label), $"'{label}' is not a valid tunnel subdomain");
            Assert.DoesNotContain(label, reserved);
        });
    }

    [Theory]
    [InlineData(SslipSite, "SSLIP_ACME_CA")]
    [InlineData(AwidSite, "AWID_ACME_CA")]
    public void Each_staging_hostname_group_uses_only_its_own_explicit_acme_ca(string site, string caVariable)
    {
        var directives = Directives("deploy/Caddyfile.staging");
        var body = TopLevelBlocks(directives).Single(block => block.Address == site).Body;

        // Exactly one explicit ACME issuer taken from this group's CA variable; no acme_ca and no ZeroSSL, so
        // Caddy's default issuers (Let's Encrypt production, ZeroSSL) never apply. CI checks the adapted JSON as well.
        Assert.Single(Regex.Matches(body, @"^\s*issuer\s", RegexOptions.Multiline));
        Assert.Matches(@"(?m)^\s*issuer acme \{\s*$", body);
        var dir = Assert.Single(Regex.Matches(body, @"(?m)^\s*dir (\S+)\s*$"));
        Assert.Equal("{$" + caVariable + "}", dir.Groups[1].Value);
        Assert.DoesNotContain("acme_ca", body);
        Assert.DoesNotContain("zerossl", body, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"(?m)^\s*import gateway\s*$", body);

        // The shared variable from before is gone, so one group's CA can never follow the other's.
        Assert.DoesNotContain("{$ACME_CA}", directives);
    }

    [Fact]
    public void Sslip_group_keeps_its_http_and_tls_alpn_certificate_flow_without_dns_credentials()
    {
        var body = TopLevelBlocks(Directives("deploy/Caddyfile.staging")).Single(block => block.Address == SslipSite).Body;

        Assert.DoesNotContain("dns", body);
        Assert.DoesNotContain("CLOUDFLARE", body);
        Assert.DoesNotContain("secrets", body);
        Assert.DoesNotContain("disable_", body);
        Assert.DoesNotContain("*.", body);
    }

    [Fact]
    public void Awid_group_uses_only_the_cloudflare_dns_challenge_with_the_token_read_from_the_secret_file()
    {
        var directives = Directives("deploy/Caddyfile.staging");
        var body = TopLevelBlocks(directives).Single(block => block.Address == AwidSite).Body;

        Assert.Single(Regex.Matches(body, @"(?m)^\s*dns\s"));
        Assert.Matches(@"(?m)^\s*dns cloudflare \{file\./run/secrets/cloudflare_api_token\}\s*$", body);
        Assert.Matches(@"(?m)^\s*disable_http_challenge\s*$", body);
        Assert.Matches(@"(?m)^\s*disable_tlsalpn_challenge\s*$", body);

        // Neither {$VAR} (substituted into the adapted and autosaved JSON) nor {env.VAR} (visible in docker inspect).
        Assert.DoesNotContain("CLOUDFLARE_API_TOKEN", directives);
    }

    [Fact]
    public void Both_staging_groups_proxy_exactly_like_production()
    {
        // The production site block minus its tls block must equal the shared (gateway) snippet.
        var production = TopLevelBlocks(Directives("deploy/Caddyfile")).Single(block => block.Address.Length > 0).Body;
        var withoutTls = Regex.Replace(production, @"(?ms)^\ttls \{.*?^\t\}\n", "");
        var snippet = TopLevelBlocks(Directives("deploy/Caddyfile.staging")).Single(block => block.Address == "(gateway)").Body;

        Assert.Equal(Normalize(withoutTls), Normalize(snippet));

        static string Normalize(string body) =>
            string.Join('\n', body.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
    }

    [Fact]
    public void Staging_override_only_changes_caddy_and_gives_it_the_secret_file_but_no_token_in_its_environment()
    {
        var lines = File.ReadAllLines(RepoFile("deploy/docker-compose.staging.yml"))
            .Where(line => !line.TrimStart().StartsWith('#') && line.Trim().Length > 0)
            .ToArray();

        // No project name, volumes or networks of its own: only Caddy's settings and the secret's source.
        Assert.Equal(["services:", "secrets:"], lines.Where(line => !line.StartsWith(' ')));

        var servicesSection = Section(lines, "services:");
        var services = servicesSection.Where(line => Regex.IsMatch(line, @"^  \S+:\s*$")).Select(line => line.Trim().TrimEnd(':'));
        Assert.Equal(["caddy"], services);
        Assert.DoesNotContain(lines, line => line.Contains("ports"));
        Assert.Contains(servicesSection, line => line.Trim() == "- ./Caddyfile.staging:/etc/caddy/Caddyfile:ro");

        // Both CAs and the sslip.io name must be chosen explicitly: required (:?), never defaulted (:-).
        foreach (var variable in new[] { "SSLIP_ACME_CA", "AWID_ACME_CA", "SSLIP_DOMAIN" })
        {
            var line = Assert.Single(servicesSection, l => l.Trim().StartsWith(variable + ":"));
            Assert.Contains("${" + variable + ":?", line);
        }

        Assert.DoesNotContain(lines, line => Regex.IsMatch(line, @"^\s*ACME_CA:"));
        Assert.DoesNotContain(lines, line => line.Contains(":-"));

        // The token only as a file, mounted into Caddy alone; its environment gets a fixed non-secret value instead
        // of whatever deploy/.env.staging holds.
        var token = Assert.Single(servicesSection, line => line.Trim().StartsWith("CLOUDFLARE_API_TOKEN:"));
        Assert.Equal("CLOUDFLARE_API_TOKEN: unused-in-staging-see-cloudflare_api_token-secret", token.Trim());
        Assert.Equal(["secrets:", "- cloudflare_api_token"],
            servicesSection.SkipWhile(line => line.Trim() != "secrets:").Take(2).Select(line => line.Trim()));
        Assert.Equal(["cloudflare_api_token:", "file: ./secrets/cloudflare_api_token"], Section(lines, "secrets:").Select(line => line.Trim()));

        // The token preflight runs first, mounted read-only, then the image's unchanged default command.
        Assert.Contains(servicesSection, line => line.Trim() == """entrypoint: ["/bin/sh", "/etc/caddy/preflight.sh"]""");
        Assert.Contains(servicesSection, line => line.Trim() == """command: ["caddy", "run", "--config", "/etc/caddy/Caddyfile", "--adapter", "caddyfile"]""");
        Assert.Contains(servicesSection, line => line.Trim() == "- ./caddy-preflight.sh:/etc/caddy/preflight.sh:ro");

        static string[] Section(string[] lines, string header) =>
            lines.SkipWhile(line => line != header).Skip(1).TakeWhile(line => line.StartsWith(' ')).ToArray();
    }

    [Fact]
    public void Token_preflight_accepts_exactly_the_cloudflare_module_token_formats_and_never_echoes_the_file()
    {
        var script = File.ReadAllText(RepoFile("deploy/caddy-preflight.sh"));

        // The module's two formats (caddy-dns/cloudflare v0.2.4), with {32,256} split to stay within musl's limit.
        Assert.Contains("""'^(cf(ut|at)_[A-Za-z0-9_-]{32,255}[A-Za-z0-9_-]?|[A-Za-z0-9_-]{35,50})$'""", script);
        Assert.Contains("LC_ALL=C grep", script);
        Assert.Contains("exec \"$@\"", script);
        // Messages name the file, never its content: nothing reads the file except grep's exit status.
        Assert.DoesNotContain("cat ", script);
        Assert.DoesNotContain("$(<", script);
        Assert.DoesNotContain("read ", script);
        Assert.DoesNotContain("\r", script);
    }

    [UnixTheory]
    [InlineData("valid", 0)]
    [InlineData("valid-with-newline", 0)]
    [InlineData("valid-cfat-256", 0)]
    [InlineData("two-trailing-newlines", 64)]
    [InlineData("trailing-space", 64)]
    [InlineData("two-lines", 64)]
    [InlineData("crlf", 64)]
    [InlineData("quoted", 64)]
    [InlineData("too-short", 64)]
    [InlineData("cfat-257", 64)]
    [InlineData("non-ascii", 64)]
    [InlineData("empty", 64)]
    [InlineData("missing", 64)]
    public async Task Token_preflight_runs_the_command_only_for_a_well_formed_file_and_never_prints_it(string kind, int expectedExit)
    {
        var fake = "FAKE" + new string('x', 36); // classic 40-character format; not a real token
        var cf256 = "cfat_" + new string('z', 256);
        var content = kind switch
        {
            "valid" => fake,
            "valid-with-newline" => fake + "\n",
            "valid-cfat-256" => cf256,
            "two-trailing-newlines" => fake + "\n\n",
            "trailing-space" => fake + " ",
            "two-lines" => fake + "\n" + fake,
            "crlf" => fake + "\r\n",
            "quoted" => $"\"{fake}\"",
            "too-short" => fake[..30],
            "cfat-257" => cf256 + "z",
            "non-ascii" => fake[..36] + "é",
            "empty" => "",
            _ => null,
        };
        var directory = Directory.CreateTempSubdirectory("awid-preflight-");
        try
        {
            var file = Path.Combine(directory.FullName, "cloudflare_api_token");
            if (content is not null)
            {
                await File.WriteAllTextAsync(file, content);
            }

            var start = new System.Diagnostics.ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { RepoFile("deploy/caddy-preflight.sh"), "echo", "command-ran" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Environment = { ["PREFLIGHT_TOKEN_FILE"] = file },
            };
            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.Equal(expectedExit, process.ExitCode);
            Assert.Equal(expectedExit == 0 ? "command-ran\n" : "", stdout);
            if (expectedExit != 0)
            {
                Assert.StartsWith("caddy-preflight: ", stderr);
            }

            Assert.DoesNotContain(fake[..20], stdout + stderr);
            Assert.DoesNotContain("zzzzzzzzzz", stdout + stderr);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_secret_file_and_env_files_stay_out_of_git_and_docker_build_contexts()
    {
        Assert.Contains("deploy/secrets/", File.ReadAllLines(RepoFile(".gitignore")));
        var rootContext = File.ReadAllLines(RepoFile(".dockerignore"));
        Assert.Contains("deploy/secrets/", rootContext);
        Assert.Contains("deploy/.env.*", rootContext);
        var caddyContext = File.ReadAllLines(RepoFile("deploy/.dockerignore"));
        Assert.Contains("secrets/", caddyContext);
        Assert.Contains(".env.*", caddyContext);
    }

    [Fact]
    public void Compose_project_and_volume_names_are_kept_from_before_the_rename()
    {
        // Renaming either would start an empty database and request new certificates (docs/staging.md).
        var lines = File.ReadAllLines(RepoFile("deploy/docker-compose.yml"));

        Assert.Contains("name: mytunnel", lines);
        var volumes = lines.SkipWhile(line => line != "volumes:").Skip(1).Select(line => line.Trim().TrimEnd(':')).Where(line => line.Length > 0);
        Assert.Equal(["pgdata", "caddy_data", "caddy_config"], volumes);
        Assert.Contains(lines, line => line.Trim() == "- caddy_data:/data");
        Assert.Contains(lines, line => line.Trim() == "- caddy_config:/config");
        Assert.Contains(lines, line => line.Trim() == "- pgdata:/var/lib/postgresql");
        Assert.Contains(lines, line => line.Trim() == "CLOUDFLARE_API_TOKEN: ${CLOUDFLARE_API_TOKEN:?set CLOUDFLARE_API_TOKEN}");
    }

    [Fact]
    public void Staging_env_example_starts_both_groups_on_the_staging_ca_and_has_no_usable_placeholder_email_or_token()
    {
        var settings = File.ReadAllLines(RepoFile("deploy/.env.staging.example"))
            .Where(line => !line.TrimStart().StartsWith('#') && line.Contains('='))
            .Select(line => line.Split('=', 2))
            .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim());

        // A new VM starts both groups on Let's Encrypt staging; each group is switched to production on its own.
        Assert.Equal("https://acme-staging-v02.api.letsencrypt.org/directory", settings["SSLIP_ACME_CA"]);
        Assert.Equal("https://acme-staging-v02.api.letsencrypt.org/directory", settings["AWID_ACME_CA"]);
        Assert.False(settings.ContainsKey("ACME_CA"), "the shared ACME_CA was replaced by one variable per hostname group");
        Assert.StartsWith("REPLACE", settings["ACME_EMAIL"]);
        Assert.Equal("", settings["POSTGRES_PASSWORD"]);
        // Only the placeholder deploy/docker-compose.yml requires; the real token lives in deploy/secrets/.
        Assert.Equal("unused-in-staging", settings["CLOUDFLARE_API_TOKEN"]);
        Assert.Equal(AwidDomain, settings["PUBLIC_DOMAIN"]);
        Assert.Equal(StagingDomain, settings["SSLIP_DOMAIN"]);
        Assert.False(settings.ContainsKey("ANONYMOUS_TUNNELS_ENABLED"), "anonymous tunnels must stay off on staging");
    }

    private const string AwidDomain = "awid.dev";
    private const string SslipSite = "{$SSLIP_DOMAIN}, demo.{$SSLIP_DOMAIN}, test.{$SSLIP_DOMAIN}";
    private const string AwidSite = "{$PUBLIC_DOMAIN}, *.{$PUBLIC_DOMAIN}";

    /// <summary>The Caddyfile without comment lines and with LF line endings.</summary>
    private static string Directives(string relativePath) =>
        string.Join('\n', File.ReadAllText(RepoFile(relativePath)).Replace("\r\n", "\n").Split('\n')
            .Where(line => !line.TrimStart().StartsWith('#')));

    /// <summary>
    /// Top-level Caddyfile blocks: the text before each outermost '{' (site addresses, a snippet name, or empty
    /// for the global options block) and everything up to its matching '}'. Placeholders such as {$VAR} and
    /// {env.VAR} contain no whitespace before their '}', so they are told apart from block braces.
    /// </summary>
    private static List<(string Address, string Body)> TopLevelBlocks(string directives)
    {
        var blocks = new List<(string, string)>();
        var depth = 0;
        string? address = null;
        var body = new List<string>();
        foreach (var line in directives.Split('\n'))
        {
            var trimmed = line.Trim();
            var opens = trimmed.EndsWith('{') ? 1 : 0;
            var closes = trimmed == "}" ? 1 : 0;
            if (depth == 0 && opens == 1)
            {
                address = trimmed[..^1].Trim();
                body.Clear();
            }
            else if (depth == 1 && closes == 1)
            {
                blocks.Add((address!, string.Join('\n', body) + "\n"));
            }
            else if (depth >= 1)
            {
                body.Add(line);
            }

            depth += opens - closes;
        }

        Assert.Equal(0, depth);
        return blocks;
    }

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
