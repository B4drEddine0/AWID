using Awid.Runtime;

namespace Awid.Tests.Runtime;

/// <summary>The one normalisation of a customer's own host name, shared by the Deploy API (what may be claimed) and the Runtime Manager (what a route may carry).</summary>
public sealed class CustomHostnameTests
{
    private static readonly string[] Reserved = ["awid.tech", "awid.dev"];

    [Theory]
    [InlineData("app.example.com", "app.example.com")]
    [InlineData("  App.Example.COM.  ", "app.example.com")]                 // case, spaces and the trailing root dot
    [InlineData("example.com", "example.com")]                              // an apex is a host name too
    [InlineData("www.example.co.uk", "www.example.co.uk")]
    [InlineData("bücher.example.org", "xn--bcher-kva.example.org")]         // international names in their ASCII (punycode) form
    [InlineData("xn--bcher-kva.example.org", "xn--bcher-kva.example.org")]
    [InlineData("a-b.c-d.example.io", "a-b.c-d.example.io")]
    public void Valid_names_are_normalised_to_one_ascii_lower_case_form(string input, string expected)
    {
        Assert.Equal((expected, (string?)null), CustomHostname.Normalize(input, Reserved));
        Assert.True(CustomHostname.IsNormalized(expected, Reserved));
    }

    [Theory]
    [InlineData(null, "Enter a domain name")]
    [InlineData("   ", "Enter a domain name")]
    [InlineData("https://app.example.com", "without http:// or https://")]
    [InlineData("http:app.example.com", "without http:// or https://")]
    [InlineData("app.example.com/path", "without a path")]
    [InlineData("app.example.com?x=1", "without a path")]
    [InlineData("user@app.example.com", "without a user name")]
    [InlineData("app.example.com:8443", "without a port")]
    [InlineData("203.0.113.10", "IP addresses cannot be used")]
    [InlineData("[2001:db8::1]", "IP addresses cannot be used")]
    [InlineData("2001:db8::1", "IP addresses cannot be used")]
    [InlineData("*.example.com", "Wildcard domains are not supported")]
    [InlineData("app .example.com", "cannot contain spaces")]
    [InlineData("localhost", "full domain name")]
    [InlineData("example", "full domain name")]
    [InlineData("app.localhost", "not public")]
    [InlineData("printer.local", "not public")]
    [InlineData("app.internal", "not public")]
    [InlineData("site.test", "not public")]
    [InlineData("-bad.example.com", "not a valid")]
    [InlineData("bad-.example.com", "not a valid")]
    [InlineData("under_score.example.com", "not a valid")]
    [InlineData("app..example.com", "not a valid")]
    [InlineData("example.123", "not a valid domain name")]
    [InlineData("shop.awid.tech", "belong to AWID")]
    [InlineData("awid.tech", "belong to AWID")]
    [InlineData("DEPLOY.AWID.TECH.", "belong to AWID")]
    [InlineData("api.awid.dev", "belong to AWID")]
    public void Unsafe_or_malformed_input_is_refused_with_a_reason_a_person_can_act_on(string? input, string reason)
    {
        var (hostname, problem) = CustomHostname.Normalize(input, Reserved);
        Assert.Null(hostname);
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void Too_long_names_and_labels_are_refused()
    {
        Assert.NotNull(CustomHostname.Normalize(new string('a', 64) + ".example.com", Reserved).Problem);
        var longName = string.Join('.', Enumerable.Repeat(new string('a', 60), 5)) + ".com";   // 309 characters
        Assert.NotNull(CustomHostname.Normalize(longName, Reserved).Problem);
    }

    [Fact]
    public void A_name_that_merely_contains_an_awid_domain_is_not_mistaken_for_one()
    {
        Assert.Equal("myawid.tech", CustomHostname.Normalize("myawid.tech", Reserved).Hostname);
        Assert.Equal("awid.tech.example.com", CustomHostname.Normalize("awid.tech.example.com", Reserved).Hostname);
    }
}
