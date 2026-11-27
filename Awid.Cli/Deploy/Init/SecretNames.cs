namespace Awid.Cli.Deploy.Init;

/// <summary>
/// The name-based heuristic that decides whether an environment variable (or a build argument) is a secret. ONE place, used by <c>awid deploy env set</c>,
/// the init explanations and the build-argument guard, so the CLI never disagrees with itself. The dashboard has the same rule in TypeScript
/// (<c>dashboard/src/envNames.ts</c>); <c>Awid.Tests/Cli/Init/SecretNamesTests</c> and the dashboard tests pin both to the same table.
///
/// The default is SECRET: a name is plain only when it is positively known to hold no credential (a well-known name, a public build-time prefix,
/// or a clearly non-sensitive suffix) AND does not contain a credential word. Anything uncertain is a secret, because a wrongly masked value costs a
/// click, and a wrongly visible one is a leak.
/// </summary>
public static class SecretNames
{
    /// <summary>Words that make a name a credential wherever they appear. They win over every "plain" rule.</summary>
    private static readonly string[] CredentialWords =
    [
        "SECRET", "PASSWORD", "PASSWD", "PASSPHRASE", "TOKEN", "PRIVATE_KEY", "PRIVATEKEY", "API_KEY", "APIKEY", "ACCESS_KEY", "SIGNING_KEY", "ENCRYPTION_KEY",
        "SECRET_KEY", "CREDENTIAL", "CLIENT_SECRET", "AUTH_KEY", "MASTER_KEY", "JWT", "SALT", "DSN", "CONNECTION_STRING", "CONNECTIONSTRING", "DATABASE_URL", "DB_URL",
        "REDIS_URL", "MONGO", "AMQP", "SMTP_URL", "WEBHOOK_URL", "BEARER", "COOKIE_SECRET", "SESSION_SECRET",
    ];

    /// <summary>The subset of <see cref="CredentialWords"/> that is unambiguous enough to REFUSE a build argument (an image-layer leak), without false positives on ordinary names.</summary>
    private static readonly string[] BuildArgCredentialWords =
        ["SECRET", "PASSWORD", "PASSWD", "PASSPHRASE", "TOKEN", "PRIVATE_KEY", "PRIVATEKEY", "API_KEY", "APIKEY", "ACCESS_KEY", "SIGNING_KEY", "CREDENTIAL", "CLIENT_SECRET"];

    /// <summary>Exact names that are plain by convention (never a credential).</summary>
    private static readonly HashSet<string> KnownPlain = new(StringComparer.OrdinalIgnoreCase)
    {
        "NODE_ENV", "PORT", "HOST", "HOSTNAME", "LOG_LEVEL", "LOGLEVEL", "TZ", "LANG", "LC_ALL", "DEBUG", "APP_ENV", "APP_NAME", "APP_URL", "APP_DEBUG", "APP_LOCALE",
        "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT", "ASPNETCORE_URLS", "RAILS_ENV", "RACK_ENV", "FLASK_ENV", "PYTHONUNBUFFERED", "NEXT_TELEMETRY_DISABLED",
        "WEB_CONCURRENCY", "NODE_OPTIONS", "JAVA_OPTS", "JAVA_TOOL_OPTIONS", "SPRING_PROFILES_ACTIVE", "LOG_FORMAT", "TRUST_PROXY", "BASE_URL", "PUBLIC_URL",
    };

    /// <summary>Prefixes of variables a framework compiles into PUBLIC browser code: plain by definition (and never a place for a secret, see <see cref="IsPublicBuildPrefix"/>).</summary>
    private static readonly string[] PublicBuildPrefixes = ["NEXT_PUBLIC_", "VITE_", "REACT_APP_", "PUBLIC_", "NUXT_PUBLIC_", "VUE_APP_", "EXPO_PUBLIC_", "GATSBY_"];

    private static readonly string[] PlainSuffixes = ["_ENABLED", "_DISABLED", "_ENV", "_MODE", "_LEVEL", "_PORT", "_TIMEOUT", "_LIMIT", "_REGION", "_LOCALE", "_THEME", "_FLAG"];

    public static bool LooksSecret(string name) => Classify(name).Secret;

    /// <summary>The decision and the reason in words (shown to the developer, so it is never a mystery why a value is masked).</summary>
    public static (bool Secret, string Reason) Classify(string name)
    {
        var upper = (name ?? "").ToUpperInvariant();

        if (CredentialWords.FirstOrDefault(upper.Contains) is { } word)
            return (true, $"the name contains '{word}'");
        if (KnownPlain.Contains(upper))
            return (false, "a well-known non-sensitive name");
        if (IsPublicBuildPrefix(upper))
            return (false, "a public build-time prefix: the value is compiled into browser code and is public by design");
        if (PlainSuffixes.Any(upper.EndsWith))
            return (false, "a non-sensitive name pattern");

        return (true, "not recognised as non-sensitive, so it is treated as a secret (override with --plain)");
    }

    public static bool IsPublicBuildPrefix(string name) =>
        PublicBuildPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when a BUILD ARGUMENT of this name must not be passed with <c>--build-arg</c>: build arguments are recorded in the image's history, so a credential there is a leak.
    /// Deliberately narrower than <see cref="LooksSecret"/>: <c>NODE_ENV</c> or <c>NEXT_PUBLIC_API_URL</c> must never be blocked. A public-prefix name that contains a credential
    /// word (<c>NEXT_PUBLIC_API_KEY</c>) IS refused: it would publish the credential to every visitor.
    /// </summary>
    public static bool IsCredentialBuildArg(string name)
    {
        var upper = (name ?? "").ToUpperInvariant();
        return BuildArgCredentialWords.Any(upper.Contains);
    }
}
