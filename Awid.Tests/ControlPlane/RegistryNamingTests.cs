using System.Text.RegularExpressions;
using Awid.ControlPlane.Registry;

namespace Awid.Tests.ControlPlane;

/// <summary>The pure parts of the registry feature: names, the back-off schedule and the stored error text. No database.</summary>
public sealed class RegistryNamingTests
{
    [Fact]
    public void Resource_names_fit_what_azure_accepts_and_embed_the_credential_id()
    {
        var id = Guid.CreateVersion7();

        var token = RegistryNaming.TokenName(id);
        var scopeMap = RegistryNaming.ScopeMapName(id);

        Assert.Matches("^[a-zA-Z0-9-]{5,50}$", token);        // Azure token names: letters, digits, hyphen, 5-50
        Assert.Matches("^[a-zA-Z0-9_-]{5,50}$", scopeMap);    // Azure scope-map names additionally allow underscore
        Assert.Equal(39, token.Length);
        Assert.Equal(39, scopeMap.Length);
        Assert.Equal($"awid-t-{id:N}", token);
        Assert.Equal($"awid-s-{id:N}", scopeMap);
        Assert.Equal(id, RegistryNaming.CredentialIdOfToken(token));
        Assert.Equal(id, RegistryNaming.CredentialIdOfScopeMap(scopeMap));
    }

    [Fact]
    public void The_namespace_is_the_canonical_user_id_the_deploy_image_policy_expects()
    {
        var user = Guid.NewGuid();

        Assert.Equal(user.ToString("D"), RegistryNaming.Namespace(user));
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegistryNaming.Namespace(user));
        Assert.Equal(36, RegistryNaming.Namespace(user).Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("awid-t-")]
    [InlineData("awid-t-0123456789abcdef0123456789abcde")]        // 31 digits
    [InlineData("awid-t-0123456789abcdef0123456789abcdef0")]      // 33 digits
    [InlineData("awid-t-0123456789ABCDEF0123456789ABCDEF")]       // upper case: we never write it, so it is not ours
    [InlineData("awid-t-0123456789abcdef0123456789abcdeg")]       // not hex
    [InlineData("awid-s-0123456789abcdef0123456789abcdef")]       // a scope map is not a token
    [InlineData("_repositories_push")]                            // Azure's own system scope map
    [InlineData("someone-elses-token")]
    public void Names_that_are_not_exactly_ours_are_not_recognised_as_ours(string name)
    {
        Assert.False(RegistryNaming.IsOurToken(name));
        Assert.Null(RegistryNaming.CredentialIdOfToken(name));
    }

    [Fact]
    public void A_scope_map_name_is_recognised_as_a_scope_map_only()
    {
        var name = RegistryNaming.ScopeMapName(Guid.NewGuid());

        Assert.True(RegistryNaming.IsOurScopeMap(name));
        Assert.False(RegistryNaming.IsOurToken(name));
        Assert.False(RegistryNaming.IsOurScopeMap("_repositories_pull"));
    }

    [Fact]
    public void Backoff_doubles_from_five_seconds_and_is_capped_at_fifteen_minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), RegistryBackoff.Delay(1));
        Assert.Equal(TimeSpan.FromSeconds(10), RegistryBackoff.Delay(2));
        Assert.Equal(TimeSpan.FromSeconds(20), RegistryBackoff.Delay(3));
        Assert.Equal(TimeSpan.FromSeconds(640), RegistryBackoff.Delay(8));
        Assert.Equal(TimeSpan.FromMinutes(15), RegistryBackoff.Delay(9));
        Assert.Equal(TimeSpan.FromMinutes(15), RegistryBackoff.Delay(10_000));
        Assert.Equal(TimeSpan.FromSeconds(5), RegistryBackoff.Delay(0));    // never a zero or negative wait
        Assert.Equal(TimeSpan.FromSeconds(5), RegistryBackoff.Delay(-3));
    }

    [Fact]
    public void Error_text_is_one_short_line_without_control_characters()
    {
        Assert.Null(RegistryErrorText.Sanitize(null));
        Assert.Null(RegistryErrorText.Sanitize("  \r\n\t "));
        Assert.Equal("a b c", RegistryErrorText.Sanitize("  a\r\n b\t\tc  "));
        Assert.Equal(RegistryErrorText.MaxLength, RegistryErrorText.Sanitize(new string('y', 10_000))!.Length);
        Assert.DoesNotMatch(@"[\u0000-\u001f]", RegistryErrorText.Sanitize("x\u0000y\u001bz")!);
    }
}
