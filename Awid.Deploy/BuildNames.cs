namespace Awid.Deploy;

/// <summary>Which build variables must not be plain: a build argument is recorded in the image's history and, with a public prefix, in the browser code. The CLI's rules (<c>SecretNames</c>); a test keeps them equal.</summary>
public static class BuildNames
{
    private static readonly string[] Credential =
        ["SECRET", "PASSWORD", "PASSWD", "PASSPHRASE", "TOKEN", "PRIVATE_KEY", "PRIVATEKEY", "API_KEY", "APIKEY", "ACCESS_KEY", "SIGNING_KEY", "CREDENTIAL", "CLIENT_SECRET"];

    private static readonly string[] PublicPrefixes = ["NEXT_PUBLIC_", "VITE_", "REACT_APP_", "PUBLIC_", "NUXT_PUBLIC_", "VUE_APP_", "EXPO_PUBLIC_", "GATSBY_"];

    public static bool IsCredential(string name) => Credential.Any(name.ToUpperInvariant().Contains);
    public static bool IsPublic(string name) => PublicPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>Why a build variable cannot be what was asked for; null when it can.</summary>
    public static string? Problem(string name, bool secret) =>
        IsPublic(name) && IsCredential(name) ? $"'{name}' would be compiled into the code every visitor downloads, and its name says it is a credential. Read it at runtime on the server instead (a runtime variable without the public prefix)."
        : IsPublic(name) && secret ? $"'{name}' is compiled into the code every visitor downloads, so it cannot be secret. Make it plain, or use a runtime variable without the public prefix."
        : !secret && IsCredential(name) ? $"'{name}' looks like a credential. A plain build variable is recorded in the image, so this one must be secret."
        : null;
}
