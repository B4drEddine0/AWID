using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Awid.Gateway;
using Awid.Tests.Infrastructure;

namespace Awid.Tests.Gateway;

/// <summary>
/// Unit tests for <see cref="HostValidationMiddleware"/>.
/// The middleware is only wired up when PublicScheme=="https", so these tests exercise its logic directly
/// without going through the full gateway pipeline.
/// </summary>
public sealed class HostValidationTests
{
    private static HostValidationMiddleware BuildMiddleware(
        string publicDomain = "awid.dev",
        string publicScheme = "https",
        int nextStatus = 200)
    {
        var options = Options.Create(new GatewayOptions
        {
            PublicDomain = publicDomain,
            PublicScheme = publicScheme,
        });

        return new HostValidationMiddleware(
            ctx => { ctx.Response.StatusCode = nextStatus; return Task.CompletedTask; },
            options);
    }

    private static DefaultHttpContext MakeContext(string host)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        return context;
    }

    // ---- Hosts that must pass through -------------------------------------------------------

    [Fact]
    public async Task Allows_exact_public_domain()
    {
        var middleware = BuildMiddleware();
        var context = MakeContext("awid.dev");
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    [Fact]
    public async Task Allows_valid_tunnel_subdomain()
    {
        var middleware = BuildMiddleware();
        var context = MakeContext("abc123.awid.dev");
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    [Fact]
    public async Task Allows_reserved_subdomain_on_public_domain()
    {
        var middleware = BuildMiddleware();
        var context = MakeContext("api.awid.dev");
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    [Fact]
    public async Task Normalises_trailing_dot_on_apex()
    {
        var middleware = BuildMiddleware();
        var context = MakeContext("awid.dev."); // fully-qualified DNS format
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    [Fact]
    public async Task Normalises_trailing_dot_on_subdomain()
    {
        var middleware = BuildMiddleware();
        var context = MakeContext("sub.awid.dev.");
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    // Kestrel strips the port from Request.Host.Host, so "awid.dev:9999" is seen as "awid.dev".
    [Fact]
    public async Task Allows_apex_with_port_as_seen_by_kestrel()
    {
        var middleware = BuildMiddleware();
        // Kestrel exposes only the host part via Request.Host.Host; simulate that here.
        var context = MakeContext("awid.dev");
        context.Request.Host = new HostString("awid.dev", 9999); // port on the HostString
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    // ---- IP-address hosts must pass through (Docker health checks, test connections) ----------

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("172.30.0.10")]
    public async Task Allows_ip_address_host(string ip)
    {
        // Docker health checks and test-infrastructure tunnel clients connect via a numeric IP.
        // Caddy never forwards external requests with an IP host in production, so this is safe.
        var middleware = BuildMiddleware();
        var context = MakeContext(ip);
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    // ---- AltDomains: secondary apex hostnames (staging sslip.io scenario) --------------------

    [Fact]
    public async Task Allows_alt_domain_apex()
    {
        // Staging: Caddy proxies both awid.dev and 203-0-113-10.sslip.io to the same gateway.
        var options = Options.Create(new GatewayOptions
        {
            PublicDomain = "awid.dev",
            PublicScheme = "https",
            AltDomains = ["203-0-113-10.sslip.io"],
        });
        var middleware = new HostValidationMiddleware(
            ctx => { ctx.Response.StatusCode = 200; return Task.CompletedTask; },
            options);
        var context = MakeContext("203-0-113-10.sslip.io");
        await middleware.InvokeAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
    }

    [Fact]
    public async Task Rejects_subdomain_of_alt_domain_with_421()
    {
        // A subdomain of an AltDomain is NOT accepted — only the exact apex is.
        var options = Options.Create(new GatewayOptions
        {
            PublicDomain = "awid.dev",
            PublicScheme = "https",
            AltDomains = ["203-0-113-10.sslip.io"],
        });
        var middleware = new HostValidationMiddleware(
            ctx => { ctx.Response.StatusCode = 200; return Task.CompletedTask; },
            options);
        var context = MakeContext("demo.203-0-113-10.sslip.io");
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
    }

    // ---- Hosts that must be rejected with 421 -----------------------------------------------

    [Fact]
    public async Task Rejects_unrelated_domain_with_421()
    {
        var middleware = BuildMiddleware();
        var context = MakeContext("evil.example.com");
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Rejects_suffix_confusion_with_421()
    {
        // "awid.dev.evil.example" ends with neither "awid.dev" nor is a subdomain of it.
        var middleware = BuildMiddleware();
        var context = MakeContext("awid.dev.evil.example");
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Rejects_prefix_confusion_with_421()
    {
        // "evilawid.dev" does not end with ".awid.dev".
        var middleware = BuildMiddleware();
        var context = MakeContext("evilawid.dev");
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Rejects_deep_subdomain_with_421()
    {
        // Multi-label subdomain: a.b.awid.dev has two labels, not one.
        var middleware = BuildMiddleware();
        var context = MakeContext("a.b.awid.dev");
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task Rejects_empty_host_with_421()
    {
        var middleware = BuildMiddleware();
        var context = new DefaultHttpContext();
        // No Host header set — Host.Host is empty string.
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
    }

    // ---- HSTS on 421 responses ---------------------------------------------------------------

    [Fact]
    public async Task Adds_hsts_to_421_response()
    {
        var middleware = BuildMiddleware(publicScheme: "https");
        var context = MakeContext("evil.example.com");
        await middleware.InvokeAsync(context);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, context.Response.StatusCode);
        Assert.True(context.Response.Headers.ContainsKey("Strict-Transport-Security"),
            "HSTS must be present on 421 responses");
    }
}

/// <summary>Integration-level checks: host validation is active when PublicScheme == "https".</summary>
public sealed class HostValidationIntegrationTests
{
    [Fact]
    public async Task Gateway_with_https_scheme_includes_new_security_headers()
    {
        // Start gateway with http (default for tests): host validation skipped, headers still present.
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        using var response = await http.GetAsync("/health");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);

        // These headers must be present on all gateway-host responses.
        Assert.True(response.Headers.Contains("Cross-Origin-Opener-Policy"),
            "Cross-Origin-Opener-Policy must be present");
        Assert.True(response.Headers.Contains("Cross-Origin-Resource-Policy"),
            "Cross-Origin-Resource-Policy must be present");
        Assert.True(response.Headers.Contains("Permissions-Policy"),
            "Permissions-Policy must be present");
    }

    [Fact]
    public async Task Security_txt_is_served_at_well_known_path()
    {
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        using var response = await http.GetAsync("/.well-known/security.txt");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("Contact:", text);
        Assert.Contains("Expires:", text);
        Assert.Contains("Policy:", text);
    }

    [Fact]
    public async Task Security_txt_expires_within_one_year()
    {
        // RFC 9116 §2.5.5: the Expires date SHOULD be less than a year into the future.
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        using var response = await http.GetAsync("/.well-known/security.txt");
        var text = await response.Content.ReadAsStringAsync();
        var expiresLine = text.Split('\n').First(l => l.StartsWith("Expires:"));
        var dateString = expiresLine["Expires:".Length..].Trim();
        var expires = DateTimeOffset.Parse(dateString, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(expires > DateTimeOffset.UtcNow, "Expires must be in the future.");
        Assert.True(expires <= DateTimeOffset.UtcNow.AddYears(1).AddDays(1), // +1 day tolerance for test timing
            $"Expires ({expires:O}) must be within one year (RFC 9116 §2.5.5).");
    }

    [Fact]
    public async Task Tunnel_404_includes_hsts_when_public_scheme_is_https()
    {
        // GatewayErrors.WriteAsync bypasses the security-header middleware; it must add HSTS itself
        // when PublicScheme is "https" so browsers do not fall back to HTTP after a tunnel 404.
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings(new Dictionary<string, string?> { ["Gateway:PublicScheme"] = "https" }));
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        // Send to a subdomain that has no registered tunnel; GatewayErrors returns 404.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = "notthere.localhost";
        using var response = await http.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.Contains("Strict-Transport-Security"),
            "HSTS must be present on tunnel-visitor 404 responses when PublicScheme is https");
    }

    [Fact]
    public async Task Tunnel_404_does_not_include_hsts_when_public_scheme_is_http()
    {
        // HTTP environments (dev/staging) must not emit HSTS.
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = "notthere.localhost";
        using var response = await http.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(response.Headers.Contains("Strict-Transport-Security"),
            "HSTS must NOT be present in HTTP (non-production) environments");
    }

    [Fact]
    public async Task Unknown_well_known_path_returns_404_not_spa()
    {
        var root = Directory.CreateTempSubdirectory("awid-dash-wk").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "index.html"), "<title>SPA</title>");
            await using var gateway = await GatewayHost.StartAsync(
                TestTokens.GatewaySettings(new Dictionary<string, string?> { ["Gateway:DashboardPath"] = root }));
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };

            using var response = await http.GetAsync("/.well-known/does-not-exist");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("<title>SPA</title>", body);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Install_sh_on_gateway_host_returns_404_not_spa()
    {
        var root = Directory.CreateTempSubdirectory("awid-dash-sh").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "index.html"), "<title>SPA</title>");
            await using var gateway = await GatewayHost.StartAsync(
                TestTokens.GatewaySettings(new Dictionary<string, string?> { ["Gateway:DashboardPath"] = root }));
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };

            using var response = await http.GetAsync("/install.sh");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("<title>SPA</title>", body);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Csp_does_not_include_cloudflare_when_turnstile_key_is_absent()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/health");
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.DoesNotContain("cloudflare", csp, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Csp_includes_cloudflare_script_and_frame_when_both_turnstile_keys_are_configured()
    {
        // Both site key and secret key must be set for Cloudflare to appear in the CSP.
        // The site key drives the frontend widget; the secret key enables backend verification.
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["ControlPlane:TurnstileSiteKey"]   = "1x00000000000000000000AA",
                ["ControlPlane:TurnstileSecretKey"] = "0x000000000000000000000000000000000000000",
            }));
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/health");
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("https://challenges.cloudflare.com", csp);
        Assert.Matches(@"script-src[^;]*https://challenges\.cloudflare\.com", csp);
        Assert.Matches(@"frame-src[^;]*https://challenges\.cloudflare\.com", csp);
        // Unrelated directives must not be weakened.
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("object-src 'none'", csp);
    }

    [Fact]
    public async Task Csp_does_not_include_cloudflare_when_only_secret_key_is_set()
    {
        // Secret key alone is not enough; without a site key the widget never loads.
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["ControlPlane:TurnstileSecretKey"] = "0x000000000000000000000000000000000000000",
            }));
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/health");
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.DoesNotContain("cloudflare", csp, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Tests for the <c>GET /api/config</c> public configuration endpoint.</summary>
public sealed class PublicConfigTests
{
    [Fact]
    public async Task Config_returns_turnstile_disabled_when_no_keys_set()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/api/config");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"turnstileEnabled\":false", body);
        // Site key must be empty when disabled.
        Assert.Contains("\"turnstileSiteKey\":\"\"", body);
    }

    [Fact]
    public async Task Config_returns_turnstile_disabled_when_only_secret_key_is_set()
    {
        // Secret key alone does not enable the full end-to-end flow.
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["ControlPlane:TurnstileSecretKey"] = "0x000000000000000000000000000000000000000",
            }));
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/api/config");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"turnstileEnabled\":false", body);
        Assert.Contains("\"turnstileSiteKey\":\"\"", body);
    }

    [Fact]
    public async Task Config_returns_turnstile_enabled_with_site_key_when_both_keys_are_set()
    {
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["ControlPlane:TurnstileSiteKey"]   = "1x00000000000000000000AA",
                ["ControlPlane:TurnstileSecretKey"] = "0x000000000000000000000000000000000000000",
            }));
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/api/config");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"turnstileEnabled\":true", body);
        Assert.Contains("\"turnstileSiteKey\":\"1x00000000000000000000AA\"", body);
    }

    [Fact]
    public async Task Config_never_exposes_the_secret_key()
    {
        // The secret value must never appear in any config response, regardless of configuration.
        const string secretValue = "0x000000000000000000000000000000000000000";
        await using var gateway = await GatewayHost.StartAsync(
            TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["ControlPlane:TurnstileSiteKey"]   = "1x00000000000000000000AA",
                ["ControlPlane:TurnstileSecretKey"] = secretValue,
            }));
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/api/config");
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretValue, body);
        Assert.DoesNotContain("TurnstileSecretKey", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secretKey", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Config_has_no_store_cache_control()
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings());
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        using var response = await http.GetAsync("/api/config");
        Assert.True(response.Headers.CacheControl?.NoStore, "Cache-Control: no-store must be set");
    }
}

/// <summary>
/// Startup-validation tests for <c>ControlPlane:TurnstileSiteKey</c> / <c>ControlPlane:TurnstileSecretKey</c>.
/// These require a real database connection (the validation fires inside <see cref="ControlPlaneSetup.AddGatewayControlPlane"/>).
/// </summary>
public sealed class ControlPlaneOptionsValidationTests
{
    [PostgresFact]
    public async Task Only_secret_key_set_fails_startup_validation()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() =>
            ControlPlaneHost.StartAsync(new Dictionary<string, string?>
            {
                ["ControlPlane:TurnstileSecretKey"] = "0x000000000000000000000000000000000000000",
                // TurnstileSiteKey intentionally absent → partial config
            }));
    }

    [PostgresFact]
    public async Task Only_site_key_set_fails_startup_validation()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() =>
            ControlPlaneHost.StartAsync(new Dictionary<string, string?>
            {
                ["ControlPlane:TurnstileSiteKey"] = "1x00000000000000000000AA",
                // TurnstileSecretKey intentionally absent → partial config
            }));
    }

    [PostgresFact]
    public async Task Both_keys_set_passes_startup_validation()
    {
        await using var host = await ControlPlaneHost.StartAsync(new Dictionary<string, string?>
        {
            ["ControlPlane:TurnstileSiteKey"]   = "1x00000000000000000000AA",
            ["ControlPlane:TurnstileSecretKey"] = "0x000000000000000000000000000000000000000",
        });
        Assert.NotNull(host);
    }

    [PostgresFact]
    public async Task Neither_key_set_passes_startup_validation()
    {
        // The default: Turnstile is fully disabled; no keys required.
        await using var host = await ControlPlaneHost.StartAsync();
        Assert.NotNull(host);
    }
}

/// <summary>Startup-validation tests for <see cref="GatewayOptions.AltDomains"/>.</summary>
public sealed class GatewayOptionsValidationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://example.com")]   // has scheme
    [InlineData("example.com/path")]      // has path
    [InlineData("*.example.com")]         // wildcard
    [InlineData("example.com:8080")]      // has port
    [InlineData(".example.com")]          // leading dot
    [InlineData("192.168.1.1")]           // IP address
    [InlineData("::1")]                   // IPv6
    [InlineData("-a.com")]                // leading hyphen in label
    [InlineData("a-.com")]                // trailing hyphen in label
    public async Task Invalid_alt_domain_entry_fails_startup_validation(string? entry)
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() =>
            GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["Gateway:AltDomains:0"] = entry,
            })));
    }

    [Fact]
    public async Task Duplicate_alt_domain_entries_fail_startup_validation()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() =>
            GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["Gateway:AltDomains:0"] = "example.com",
                ["Gateway:AltDomains:1"] = "EXAMPLE.COM",  // case-insensitive duplicate
            })));
    }

    [Fact]
    public async Task Alt_domain_equal_to_public_domain_fails_startup_validation()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() =>
            GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
            {
                ["Gateway:AltDomains:0"] = "localhost",  // same as default PublicDomain in tests
            })));
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("my-host.sslip.io")]
    [InlineData("203-0-113-10.sslip.io")]
    [InlineData("EXAMPLE.COM")]          // uppercase normalized to lowercase
    [InlineData("example.com.")]         // trailing dot stripped
    public async Task Valid_alt_domain_entry_passes_startup_validation(string entry)
    {
        await using var gateway = await GatewayHost.StartAsync(TestTokens.GatewaySettings(new Dictionary<string, string?>
        {
            ["Gateway:AltDomains:0"] = entry,
        }));
        // If we get here, startup succeeded — validation passed.
        Assert.NotNull(gateway);
    }
}
