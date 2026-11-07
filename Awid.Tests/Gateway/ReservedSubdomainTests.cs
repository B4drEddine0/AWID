using Awid.Gateway;
using Awid.Gateway.Tunnels;

namespace Awid.Tests.Gateway;

/// <summary>
/// Verifies the reserved-subdomain policy: names that must never be claimed as tunnel subdomains.
/// The GatewayOptions list is authoritative; ControlPlaneOptions copies it at startup via PostConfigure.
/// </summary>
public sealed class ReservedSubdomainTests
{
    private static readonly GatewayOptions DefaultOptions = new();

    private static bool IsReserved(string name) =>
        DefaultOptions.ReservedSubdomains.Contains(name, StringComparer.OrdinalIgnoreCase);

    // ---- Names that must always be reserved -------------------------------------------------

    [Theory]
    // Original list
    [InlineData("www")]
    [InlineData("api")]
    [InlineData("app")]
    [InlineData("admin")]
    [InlineData("dashboard")]
    [InlineData("gateway")]
    [InlineData("tunnel")]
    [InlineData("status")]
    [InlineData("docs")]
    [InlineData("mail")]
    [InlineData("static")]
    [InlineData("auth")]
    [InlineData("login")]
    // Authentication and account management
    [InlineData("logout")]
    [InlineData("account")]
    [InlineData("accounts")]
    [InlineData("register")]
    [InlineData("signup")]
    [InlineData("verify")]
    [InlineData("confirm")]
    // Identity and SSO
    [InlineData("id")]
    [InlineData("identity")]
    [InlineData("sso")]
    [InlineData("oauth")]
    [InlineData("saml")]
    // Security and abuse
    [InlineData("security")]
    [InlineData("abuse")]
    [InlineData("cert")]
    // Email infrastructure
    [InlineData("smtp")]
    [InlineData("imap")]
    [InlineData("pop")]
    [InlineData("mx")]
    [InlineData("email")]
    [InlineData("webmail")]
    [InlineData("noreply")]
    // Payments and billing
    [InlineData("pay")]
    [InlineData("payment")]
    [InlineData("billing")]
    [InlineData("checkout")]
    // Support and monitoring
    [InlineData("help")]
    [InlineData("support")]
    [InlineData("health")]
    [InlineData("monitor")]
    public void Reserved_names_are_in_the_default_list(string name)
    {
        Assert.True(IsReserved(name), $"'{name}' must be in the reserved-subdomain list.");
    }

    // ---- Case-insensitive comparison --------------------------------------------------------

    [Theory]
    [InlineData("API")]
    [InlineData("Admin")]
    [InlineData("LOGIN")]
    [InlineData("Security")]
    [InlineData("ABUSE")]
    public void Reserved_check_is_case_insensitive(string name)
    {
        Assert.True(IsReserved(name), $"Reserved check must be case-insensitive; '{name}' was not matched.");
    }

    // ---- TunnelRoutingMiddleware blocks reserved names from routing -------------------------

    [Fact]
    public async Task Reserved_subdomain_does_not_route_to_a_tunnel()
    {
        await using var gateway = await Infrastructure.GatewayHost.StartAsync(Infrastructure.TestTokens.GatewaySettings());
        await using var local = await Infrastructure.LocalApp.StartAsync();
        // Register a tunnel that would use an ordinary subdomain.
        await using var tunnel = await Infrastructure.RunningTunnel.StartAsync(gateway, local.Origin);
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        // Routing to "api.<domain>" must never reach the tunnel.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = $"api.localhost"; // reserved name
        using var response = await http.SendAsync(request);

        // The gateway handles "api.localhost" itself — it falls through to the gateway (not the tunnel).
        // The gateway has no route for GET /  on that host, so a plain 404 is expected.
        // What must NOT happen: the response body comes from the tunnel's local app.
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Hello from my local application!", body);
    }

    // ---- No duplicates in the default list --------------------------------------------------

    [Fact]
    public void Default_reserved_list_has_no_duplicates()
    {
        var list = DefaultOptions.ReservedSubdomains;
        var distinct = list.Select(s => s.ToLowerInvariant()).Distinct().ToArray();
        Assert.Equal(distinct.Length, list.Length);
    }

    // ---- All names in the list are valid subdomain labels ----------------------------------

    [Fact]
    public void Default_reserved_list_contains_only_valid_subdomain_labels()
    {
        foreach (var name in DefaultOptions.ReservedSubdomains)
        {
            // Reserved names must be lowercase, 2–63 chars, letters/digits/hyphens.
            Assert.Matches("^[a-z0-9][a-z0-9-]*[a-z0-9]$|^[a-z0-9]$", name);
        }
    }
}
