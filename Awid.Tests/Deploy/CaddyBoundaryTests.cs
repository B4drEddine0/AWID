using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Awid.Runtime;

namespace Awid.Tests.Deploy;

/// <summary>
/// The Caddy access boundary (gap G9). Caddy is attached to every tenant bridge, so a tenant can open a connection to Caddy's
/// ports 80 and 443 (decision D3: tenants may reach PUBLIC Caddy routes, including another tenant's public hostname - it is the
/// same content anyone on the internet can fetch). What must hold is that nothing PRIVATE is served on those listeners and that
/// no administrative endpoint exists on the network. These tests read the repository's Caddy configuration and pin that.
///
/// WHAT THEY PROVE: properties of deploy-vm/Caddyfile, deploy-vm/docker-compose.yml and the Runtime Manager's naming rules.
/// WHAT THEY DO NOT PROVE: what a running Caddy serves. The Caddyfile was adapted with the pinned Caddy image (2.11.7) and the
/// admin-API calls CaddyClient makes were exercised against it in an isolated container (see the M1 Stage 1 report); the
/// running Deploy VM is checked in Stage 4.
/// </summary>
public sealed class CaddyBoundaryTests
{
    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private static string Read(string relative) => File.ReadAllText(RepoFile(relative)).Replace("\r\n", "\n");

    private static string CaddyfileCode => string.Join('\n', Read("deploy-vm/Caddyfile").Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    [Fact]
    public void The_admin_api_is_a_unix_socket_and_never_a_network_listener()
    {
        var admin = Regex.Matches(CaddyfileCode, @"^\s*admin\s+(\S+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(["unix//run/caddy/admin.sock|0660"], admin);     // exactly one directive, a socket with mode 0660
        Assert.DoesNotContain("2019", CaddyfileCode);
        Assert.DoesNotContain("admin off", CaddyfileCode);            // off would also stop the Runtime Manager adding routes; it must stay on the socket
        var compose = Read("deploy-vm/docker-compose.yml");
        Assert.DoesNotContain("2019", compose);                       // never published
        Assert.Contains("ports: [\"80:80\", \"443:443\"]", compose);  // the only published ports
    }

    [Fact]
    public void The_admin_socket_directory_is_mounted_into_caddy_only()
    {
        var compose = Read("deploy-vm/docker-compose.yml");
        var caddy = compose[compose.IndexOf("\n  caddy:", StringComparison.Ordinal)..compose.IndexOf("\nnetworks:", StringComparison.Ordinal)];
        var postgres = compose[compose.IndexOf("\n  postgres:", StringComparison.Ordinal)..compose.IndexOf("\n  caddy:", StringComparison.Ordinal)];

        Assert.Contains("/run/caddy:/run/caddy", caddy);
        Assert.DoesNotContain("/run/caddy", postgres);
    }

    [Fact]
    public void A_tenant_container_is_created_with_no_bind_to_any_host_socket()
    {
        // Behavioural proof is ContainerManagerTests (Binds and Mounts are null); this pins that the code never names the sockets.
        var code = string.Join('\n', File.ReadAllLines(RepoFile("Awid.Runtime/ContainerManager.cs")).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("/run/caddy", code);
        Assert.DoesNotContain("docker.sock", code);
        Assert.DoesNotContain("awid-runtime.sock", code);
        Assert.DoesNotMatch(@"\bBinds\s*=[^=]", code);   // never assigned (reading it back to REJECT a bind mount is the post-create verification)
        Assert.DoesNotMatch(@"\bMounts\s*=[^=]", code);
    }

    [Fact]
    public void The_server_name_the_runtime_manager_addresses_is_the_one_the_caddyfile_defines()
    {
        var match = Regex.Match(CaddyfileCode, @"servers\s+:443\s*\{\s*name\s+(\S+)\s*\}");
        Assert.True(match.Success, "the Caddyfile must name its HTTPS server");
        Assert.Equal(new RuntimeOptions().CaddyServerName, match.Groups[1].Value);
    }

    [Fact]
    public void The_caddyfile_exposes_no_metrics_profiling_debug_or_file_serving_endpoint()
    {
        foreach (var forbidden in new[] { @"\bmetrics\b", @"\bpprof\b", @"\bdebug\b", @"\bfile_server\b", @"\bbrowse\b", @"\bexpvar\b", @"\btemplates\b", @"\bphp_fastcgi\b", @"\bfastcgi\b" })
            Assert.False(Regex.IsMatch(CaddyfileCode, forbidden), $"unexpected directive: {forbidden}");
    }

    [Fact]
    public void Nothing_in_the_caddyfile_proxies_to_a_private_upstream_except_the_deploy_api_on_its_own_host()
    {
        // M1: no reverse_proxy at all (the Deploy API route is a placeholder until M3). When M3 adds it, it may appear only inside the
        // handler matched by the exact host deploy.<domain>, so a tenant hostname can never be routed to infrastructure.
        var lines = Read("deploy-vm/Caddyfile").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith('#') || !lines[i].Contains("reverse_proxy", StringComparison.Ordinal)) continue;
            var before = string.Join('\n', lines.Take(i));
            var openHandle = before.LastIndexOf("handle @deploy_api", StringComparison.Ordinal);
            var closedSince = openHandle >= 0 && before[openHandle..].Contains("\n\t}", StringComparison.Ordinal);
            Assert.True(openHandle >= 0 && !closedSince, $"reverse_proxy outside the deploy API handler: {lines[i].Trim()}");
        }
    }

    [Fact]
    public void Every_host_the_caddyfile_names_explicitly_is_a_reserved_name_no_tenant_can_register()
    {
        var hosts = Regex.Matches(CaddyfileCode, @"host\s+([a-z0-9-]+)\.\{\$DEPLOY_DOMAIN\}").Select(m => m.Groups[1].Value).ToList();

        Assert.Contains("deploy", hosts);                              // deploy.<domain> is the Deploy API
        foreach (var host in hosts) Assert.Contains(host, TenantNaming.ReservedNames);
    }

    [Fact]
    public void Explicit_hosts_are_handled_before_the_catch_all_which_serves_a_static_503()
    {
        var code = CaddyfileCode;
        var deployApi = code.IndexOf("handle @deploy_api", StringComparison.Ordinal);
        var health = code.IndexOf("handle /health", StringComparison.Ordinal);
        var catchAll = code.IndexOf("\thandle {", StringComparison.Ordinal);

        Assert.True(deployApi > 0 && health > 0 && catchAll > deployApi && catchAll > health, "the catch-all handler must come last");
        Assert.Matches(@"handle \{\s+respond ""No deployment at this address"" 503\s+\}", code);
    }

    [Fact]
    public void The_apex_and_www_redirect_to_the_website_and_can_never_be_a_deployment()
    {
        var code = CaddyfileCode;
        Assert.Matches(@"@apex \{\s+host \{\$DEPLOY_DOMAIN\} www\.\{\$DEPLOY_DOMAIN\}\s+\}", code);
        Assert.Matches(@"handle @apex \{\s+redir \{\$AWID_WEBSITE_URL:https://awid\.dev\}\{uri\} 302\s+\}", code);
        Assert.True(code.IndexOf("handle @apex", StringComparison.Ordinal) < code.IndexOf("\thandle {", StringComparison.Ordinal), "the apex redirect must come before the catch-all");
        Assert.Contains("www", TenantNaming.ReservedNames);   // no tenant can ever own www.<domain>
    }

    [Fact]
    public void The_health_probe_answers_with_static_content_and_reveals_nothing()
    {
        var health = Regex.Match(CaddyfileCode, @"handle /health \{\s+respond `([^`]+)` 200\s+\}");
        Assert.True(health.Success);
        Assert.Equal("""{"status":"Healthy","service":"Caddy"}""", health.Groups[1].Value);
    }

    [Fact]
    public void Every_site_logs_through_the_one_filter_that_drops_uris_headers_addresses_tls_details_and_response_headers()
    {
        var code = CaddyfileCode;

        // Exactly one log block, in the snippet; no site may define its own (it could forget a field).
        Assert.Single(Regex.Matches(code, @"(?m)^\s*log\s*\{"));
        var snippet = Regex.Match(code, @"\(access_log\)\s*\{(?<body>.*?)\n\}", RegexOptions.Singleline);
        Assert.True(snippet.Success, "the access_log snippet is missing");
        foreach (var field in new[] { "request>uri", "request>headers", "request>tls", "request>remote_ip", "request>remote_port", "request>client_ip", "resp_headers" })
            Assert.Matches($@"\n\s*{Regex.Escape(field)} delete\n", snippet.Groups["body"].Value);

        // Every site block imports it: the AWID names AND the catch-all that custom domains and unknown names are logged under.
        // A site block opens at column 0 with "<addresses> {"; the global options ("{" alone) and the snippet ("(name) {") are not sites.
        var sites = Regex.Matches(code, @"(?m)^(?<head>(?!\{\s*$)[^\s#(][^\n]*?)\s*\{[ \t]*$").Select(m => m.Groups["head"].Value.Trim()).ToList();
        Assert.Equal(["{$DEPLOY_DOMAIN}, *.{$DEPLOY_DOMAIN}", "https://"], sites);
        Assert.Equal(sites.Count, Regex.Matches(code, @"(?m)^\s*import access_log\s*$").Count);
    }

    [Fact]
    public void The_deploy_vm_caddyfile_never_enables_on_demand_tls_and_the_catch_all_site_has_no_tls_of_its_own()
    {
        var code = CaddyfileCode;
        Assert.DoesNotContain("on_demand", code);
        Assert.DoesNotContain("on-demand", code);
        Assert.DoesNotContain("ask ", code);   // the on-demand permission endpoint
        var catchAll = code[code.IndexOf("\nhttps:// {", StringComparison.Ordinal)..];
        Assert.DoesNotContain("tls", catchAll);
        Assert.DoesNotContain("reverse_proxy", catchAll);
        Assert.Matches(@"https:// \{\s+import access_log\s+respond ""No deployment at this address"" 503\s+\}", catchAll);
    }

    [Fact]
    public void The_architecture_records_the_decision_that_tenants_may_reach_public_routes_and_what_protects_the_rest()
    {
        var doc = Read("docs/deploy-architecture.md");
        Assert.Contains("Caddy access boundary", doc);
        Assert.Contains("public route", doc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("reserved", doc, StringComparison.OrdinalIgnoreCase);
    }
}
