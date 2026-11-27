using Awid.Cli.Deploy.Init;

namespace Awid.Tests.Cli.Init;

/// <summary>
/// The name-based secret heuristic. The default is SECRET: only a positively non-sensitive name is plain, and a credential word always wins. The same table is pinned in
/// <c>dashboard/src/envNames.test.ts</c> so that the CLI and the dashboard never disagree about what gets masked.
/// </summary>
public sealed class SecretNamesTests
{
    [Theory]
    [InlineData("DATABASE_URL")]
    [InlineData("STRIPE_SECRET_KEY")]
    [InlineData("API_TOKEN")]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("DB_PASSWORD")]
    [InlineData("db_password")]
    [InlineData("JWT_SIGNING_KEY")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    [InlineData("SENTRY_DSN")]
    [InlineData("REDIS_URL")]
    [InlineData("MONGODB_URI")]
    [InlineData("SESSION_SECRET")]
    [InlineData("PRIVATE_KEY")]
    [InlineData("NEXT_PUBLIC_API_KEY")]          // a public prefix does NOT make a credential word plain
    [InlineData("VITE_SECRET_TOKEN")]
    [InlineData("SOMETHING_UNKNOWN")]             // uncertain: secret by default
    [InlineData("FOO")]
    public void Credential_names_and_anything_uncertain_are_secret(string name)
    {
        Assert.True(SecretNames.LooksSecret(name), name);
    }

    [Theory]
    [InlineData("NODE_ENV")]
    [InlineData("PORT")]
    [InlineData("LOG_LEVEL")]
    [InlineData("TZ")]
    [InlineData("ASPNETCORE_ENVIRONMENT")]
    [InlineData("NEXT_PUBLIC_API_URL")]
    [InlineData("VITE_APP_TITLE")]
    [InlineData("REACT_APP_VERSION")]
    [InlineData("FEATURE_X_ENABLED")]
    [InlineData("CACHE_MODE")]
    [InlineData("node_env")]
    public void Positively_non_sensitive_names_are_plain(string name)
    {
        var (secret, reason) = SecretNames.Classify(name);

        Assert.False(secret, name);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void A_decision_always_comes_with_a_reason_the_developer_can_read()
    {
        Assert.Contains("TOKEN", SecretNames.Classify("API_TOKEN").Reason);
        Assert.Contains("--plain", SecretNames.Classify("FOO").Reason);
        Assert.Contains("public", SecretNames.Classify("NEXT_PUBLIC_API_URL").Reason);
    }

    [Theory]
    [InlineData("NPM_TOKEN", true)]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("DB_PASSWORD", true)]
    [InlineData("API_KEY", true)]
    [InlineData("NEXT_PUBLIC_API_KEY", true)]     // would publish the credential to every visitor
    [InlineData("AWS_SECRET_ACCESS_KEY", true)]
    [InlineData("NODE_ENV", false)]               // ordinary build arguments are never blocked
    [InlineData("NEXT_PUBLIC_API_URL", false)]
    [InlineData("VITE_APP_TITLE", false)]
    [InlineData("APP_VERSION", false)]
    [InlineData("BUILD_NUMBER", false)]
    [InlineData("DATABASE_URL", false)]           // secret as a variable, but not one of the words that justify refusing a build argument
    public void Only_credential_words_make_a_build_argument_refused(string name, bool refused)
    {
        Assert.Equal(refused, SecretNames.IsCredentialBuildArg(name));
    }

    [Theory]
    [InlineData("NEXT_PUBLIC_X", true)]
    [InlineData("VITE_X", true)]
    [InlineData("REACT_APP_X", true)]
    [InlineData("next_public_x", true)]
    [InlineData("NEXTPUBLIC_X", false)]
    [InlineData("MY_NEXT_PUBLIC_X", false)]
    public void Public_build_prefixes_are_recognised_by_prefix_only(string name, bool expected)
    {
        Assert.Equal(expected, SecretNames.IsPublicBuildPrefix(name));
    }
}
