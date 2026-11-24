namespace Awid.ControlPlane.Registry;

/// <summary>The lifecycle of a <see cref="Data.RegistryCredential"/> row. Stored as text; a check constraint keeps the column to exactly these values.</summary>
public static class RegistryCredentialStates
{
    /// <summary>The row exists and the Azure calls are in flight. Counts as the user's one open credential.</summary>
    public const string Pending = "pending";

    /// <summary>The password was handed to the caller. Counts as the user's one open credential.</summary>
    public const string Active = "active";

    /// <summary>Expired, revoked or failed: the janitor deletes the Azure token, then the scope map.</summary>
    public const string Revoking = "revoking";

    /// <summary>Both Azure resources are gone. Kept for 30 days for support, then purged.</summary>
    public const string Closed = "closed";
}

/// <summary>Why a credential left <c>pending</c>/<c>active</c>. Stored as text.</summary>
public static class RegistryRevokeReasons
{
    public const string Expired = "expired";
    public const string RevokedByUser = "revoked_by_user";
    public const string Operator = "operator";
    public const string Failed = "failed";
    public const string Abandoned = "abandoned";
}

/// <summary>
/// Names of the Azure resources and the registry namespace. Everything is derived from ids the Gateway generated or authenticated - never from client input -
/// so a name can never be chosen by a user, and the janitor can recognise exactly what it created.
/// </summary>
public static class RegistryNaming
{
    public const string TokenPrefix = "awid-t-";
    public const string ScopeMapPrefix = "awid-s-";

    /// <summary>The password slot generated for every credential. One password per token, so there is never a second slot to forget to delete.</summary>
    public const string PasswordName = "password1";

    /// <summary>Azure token name (<c>^[a-zA-Z0-9-]{5,50}$</c>): <c>awid-t-</c> plus the 32 hex digits of the credential id. 39 characters.</summary>
    public static string TokenName(Guid credentialId) => TokenPrefix + credentialId.ToString("N");

    /// <summary>Azure scope-map name (<c>^[a-zA-Z0-9-_]{5,50}$</c>): <c>awid-s-</c> plus the 32 hex digits of the credential id. 39 characters.</summary>
    public static string ScopeMapName(Guid credentialId) => ScopeMapPrefix + credentialId.ToString("N");

    /// <summary>
    /// The registry namespace of a user: the user id in its canonical 36-character form. It is the same string the Deploy API's image policy requires as the
    /// image's namespace (<c>host/{ownerId}/app@sha256:...</c>); a cross-project test pins the two together.
    /// </summary>
    public static string Namespace(Guid userId) => userId.ToString("D");

    /// <summary>True for names this feature creates. Anything else in the registry (other tokens, the system <c>_repositories_*</c> scope maps) is not ours to touch.</summary>
    public static bool IsOurToken(string name) => TryParse(name, TokenPrefix, out _);

    public static bool IsOurScopeMap(string name) => TryParse(name, ScopeMapPrefix, out _);

    /// <summary>The credential id inside one of our resource names, or null when the name is not exactly <c>prefix + 32 lowercase hex digits</c>.</summary>
    public static Guid? CredentialIdOfToken(string name) => TryParse(name, TokenPrefix, out var id) ? id : null;

    public static Guid? CredentialIdOfScopeMap(string name) => TryParse(name, ScopeMapPrefix, out var id) ? id : null;

    private static bool TryParse(string name, string prefix, out Guid id)
    {
        id = Guid.Empty;
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length != prefix.Length + 32) return false;
        var hex = name.AsSpan(prefix.Length);
        foreach (var c in hex)
        {
            if (!(c is >= '0' and <= '9' || c is >= 'a' and <= 'f')) return false;
        }

        return Guid.TryParseExact(hex, "N", out id);
    }
}

/// <summary>Back-off for a <c>revoking</c> row whose cleanup keeps failing: 5 s, 10 s, 20 s, ... capped at 15 minutes.</summary>
public static class RegistryBackoff
{
    public static readonly TimeSpan Initial = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan Maximum = TimeSpan.FromMinutes(15);

    /// <param name="attempts">Failed attempts so far, including the one that just failed (at least 1).</param>
    public static TimeSpan Delay(int attempts)
    {
        if (attempts < 1) attempts = 1;
        var shift = Math.Min(attempts - 1, 20);
        var delay = TimeSpan.FromTicks(Initial.Ticks << shift);
        return delay > Maximum ? Maximum : delay;
    }
}
