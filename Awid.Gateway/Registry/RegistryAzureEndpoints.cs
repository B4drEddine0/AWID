namespace Awid.Gateway.Registry;

/// <summary>
/// Where the registry issuer talks to and how patiently. These are deliberately NOT part of <see cref="RegistryOptions"/> and are never bound from configuration or
/// the environment: a setting that could repoint the Azure endpoints would let anyone who can edit the Gateway's environment send the managed identity's token
/// anywhere. Production uses the defaults; tests register their own instance in dependency injection to point at a local fake.
/// </summary>
public sealed record RegistryAzureEndpoints
{
    /// <summary>The only api-version of Microsoft.ContainerRegistry the issuer speaks. The token, scope-map and generateCredentials schemas are identical across the versions that exist.</summary>
    public const string ArmApiVersion = "2025-04-01";

    /// <summary>The Instance Metadata Service identity endpoint's api-version.</summary>
    public const string ImdsApiVersion = "2018-02-01";

    /// <summary>Azure Instance Metadata Service. A link-local address that is reachable only from the VM itself.</summary>
    public Uri ImdsBase { get; init; } = new("http://169.254.169.254");

    /// <summary>Azure Resource Manager. Everything the issuer sends here carries the managed identity's bearer token, and every URL it is told to follow must stay on this origin.</summary>
    public Uri ArmBase { get; init; } = new("https://management.azure.com");

    /// <summary>The audience of the token requested from IMDS.</summary>
    public string ArmResource { get; init; } = "https://management.azure.com/";

    /// <summary>One ARM request, including reading its response.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>One IMDS request. IMDS answers locally; a slow answer means it is unhealthy.</summary>
    public TimeSpan ImdsRequestTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Attempts per ARM request on a transient failure (429, 5xx, network error).</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>Attempts to obtain a token from IMDS (Microsoft's guidance is to retry 404, 410, 429 and 5xx).</summary>
    public int ImdsAttempts { get; init; } = 4;

    public TimeSpan RetryBackoff { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest the issuer waits because a server said <c>Retry-After</c>; a longer request is reported to the caller instead.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Delay between polls of a long-running operation when the server gives no <c>Retry-After</c>.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan MaxPollDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>A long-running operation that has not finished after this many polls is abandoned (the overall deadline normally ends it long before).</summary>
    public int MaxPolls { get; init; } = 300;

    /// <summary>A cached token is refreshed this long before it expires.</summary>
    public TimeSpan TokenRefreshMargin { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The largest response body the issuer will read, from either service.</summary>
    public int MaxResponseBytes { get; init; } = 256 * 1024;
}
