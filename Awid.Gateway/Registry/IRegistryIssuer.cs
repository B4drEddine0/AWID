namespace Awid.Gateway.Registry;

/// <summary>What the issuer creates for one credential. Every name and the namespace come from the Gateway's own records, never from the client.</summary>
/// <param name="Namespace">The user's registry namespace: their user id in its 36-character form. The scope map confines the token to <c>{Namespace}/*</c>.</param>
/// <param name="ExpiresAt">When the generated password must stop working.</param>
public sealed record RegistryIssueRequest(Guid CredentialId, string Namespace, string TokenName, string ScopeMapName, string PasswordName, DateTimeOffset ExpiresAt);

/// <summary>A freshly generated registry login. The only place the password exists; it is never stored, logged or audited, and <see cref="ToString"/> hides it.</summary>
public sealed class RegistryIssuedCredential(string username, string password, DateTimeOffset expiresAt)
{
    public string Username { get; } = username;

    public string Password { get; } = password;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    public override string ToString() => $"RegistryIssuedCredential {{ Username = {Username}, Password = ***, ExpiresAt = {ExpiresAt:O} }}";
}

public enum RegistryIssuerFailure
{
    /// <summary>A server or network error that may well pass: 5xx, timeout, connection failure, IMDS not answering. Retry later.</summary>
    Unavailable,

    /// <summary>Azure is throttling the requests (429). <see cref="RegistryIssuerException.RetryAfter"/> says when to come back.</summary>
    Throttled,

    /// <summary>The Gateway is not allowed to do this: 401 or 403 from ARM, or IMDS has no such identity. A configuration problem that retrying does not fix.</summary>
    Unauthorized,

    /// <summary>Azure refused the request itself (4xx other than the above) or an operation ended in Failed/Canceled. Retrying the same request will not help.</summary>
    Rejected,

    /// <summary>A response that is not what the API contract says (malformed, too large, a redirect, a poll URL that leaves ARM...). Never trusted, never followed.</summary>
    Protocol,
}

/// <summary>
/// A failure of the issuer. The message is safe to log: it holds the operation, the HTTP status and, when Azure sent one in the usual envelope, its short error code
/// (restricted to a safe alphabet) - never a response body, a URL query, a token or a password.
/// </summary>
public sealed class RegistryIssuerException(RegistryIssuerFailure kind, string message, int? statusCode = null, string? armErrorCode = null, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public RegistryIssuerFailure Kind { get; } = kind;

    public int? StatusCode { get; } = statusCode;

    /// <summary>The <c>error.code</c> of an ARM error envelope, when present and made only of letters, digits, '.', '_' and '-'.</summary>
    public string? ArmErrorCode { get; } = armErrorCode;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Everything the Gateway does in the Azure Container Registry. Implemented by <see cref="AcrRegistryIssuer"/>; the abstraction exists so the credential service,
/// the janitor and their tests do not depend on Azure. Throws <see cref="RegistryIssuerException"/> (and lets <see cref="OperationCanceledException"/> through).
/// </summary>
public interface IRegistryIssuer
{
    /// <summary>
    /// Creates the scope map (confined to the user's namespace), then the token bound to it, then generates the one password. A failure after a step leaves what was
    /// already created in place: the caller's database row names it, and the janitor deletes it.
    /// </summary>
    Task<RegistryIssuedCredential> IssueAsync(RegistryIssueRequest request, CancellationToken cancellationToken);

    /// <summary>Deletes a token by name. A token that does not exist counts as deleted.</summary>
    Task DeleteTokenAsync(string tokenName, CancellationToken cancellationToken);

    /// <summary>Deletes a scope map by name. A scope map that does not exist counts as deleted.</summary>
    Task DeleteScopeMapAsync(string scopeMapName, CancellationToken cancellationToken);

    /// <summary>The names of every token in the registry (all pages), for reconciliation.</summary>
    Task<IReadOnlyList<string>> ListTokenNamesAsync(CancellationToken cancellationToken);

    /// <summary>The names of every scope map in the registry (all pages), including Azure's own system scope maps.</summary>
    Task<IReadOnlyList<string>> ListScopeMapNamesAsync(CancellationToken cancellationToken);
}
