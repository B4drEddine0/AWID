using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;

namespace Awid.Deploy;

/// <summary>The environment of a deployment could not be protected or read back. The message never contains a name or a value.</summary>
public sealed class EnvironmentProtectionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Protects the environment variables of deployments (they are the tenants' secrets) before they reach the database, and reads them back.
///
/// <b>Stored form.</b> The text kept in <c>deployments.env_vars_json</c> and inside <c>previous_config_json</c> is <c>dp1:</c> followed by an ASP.NET Core Data Protection
/// payload of the JSON object. Anything else is the LEGACY form (the JSON object in clear, as written before environments were protected): it is still read, so a database
/// from before this change keeps working, and <see cref="EnvironmentEncryptionMigration"/> rewrites it in the protected form at start.
///
/// <b>Fail closed.</b> Every method throws <see cref="EnvironmentProtectionException"/> when it cannot do its job (no key ring, a payload that no key can open, damaged text):
/// nothing is stored in clear and nothing is guessed. Callers decide what that means for their operation; none of them falls back to plain text.
///
/// <b>Where it is used.</b> The stored form is what repositories, snapshots and rollbacks carry around. It is opened only where the values are needed: to start a container
/// (<see cref="DeploymentUpdater"/>, the reconciliation's restart) and to list the NAMES for the API (never the values).
/// </summary>
public interface IEnvironmentProtector
{
    /// <summary>The stored (protected) form of an environment.</summary>
    string Protect(IReadOnlyDictionary<string, string> environment);

    /// <summary>The environment held by a stored value, in the protected or the legacy form.</summary>
    Dictionary<string, string> Unprotect(string stored);

    /// <summary>The variable names, sorted, of a stored value; never a value.</summary>
    string[] Names(string stored);

    /// <summary>True for the protected form; false for the legacy clear-text form.</summary>
    bool IsProtected(string stored);

    /// <summary>Protects and reads back a random value; throws when the key ring cannot do either. Run at start so that a Deploy API that cannot protect secrets does not run.</summary>
    void SelfTest();
}

public sealed class DataProtectionEnvironmentProtector(IDataProtectionProvider provider) : IEnvironmentProtector
{
    /// <summary>Marks the protected form and its format version.</summary>
    public const string Prefix = "dp1:";

    /// <summary>Changing the purpose makes every stored value unreadable: it is part of the key derivation. Never change it.</summary>
    public const string Purpose = "Awid.Deploy.DeploymentEnvironment.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public bool IsProtected(string stored) => stored.StartsWith(Prefix, StringComparison.Ordinal);

    public string Protect(IReadOnlyDictionary<string, string> environment)
    {
        try
        {
            return Prefix + _protector.Protect(JsonSerializer.Serialize(environment));
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new EnvironmentProtectionException("The environment variables could not be protected (is the key ring writable?).", ex);
        }
    }

    public Dictionary<string, string> Unprotect(string stored)
    {
        string json;
        if (IsProtected(stored))
        {
            try
            {
                json = _protector.Unprotect(stored[Prefix.Length..]);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw new EnvironmentProtectionException("The stored environment variables could not be opened (is the key ring the one they were protected with?).", ex);
            }
        }
        else
        {
            json = stored;   // the legacy form
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? throw new EnvironmentProtectionException("The stored environment variables are empty or unreadable.");
        }
        catch (JsonException ex)
        {
            throw new EnvironmentProtectionException("The stored environment variables are not a valid object.", ex);
        }
    }

    public string[] Names(string stored) => [.. Unprotect(stored).Keys.Order(StringComparer.Ordinal)];

    public void SelfTest()
    {
        var canary = new Dictionary<string, string> { ["canary"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) };
        var back = Unprotect(Protect(canary));
        if (back.Count != 1 || back.GetValueOrDefault("canary") != canary["canary"])
            throw new EnvironmentProtectionException("The key ring did not return what it protected.");
    }
}

public static class EnvironmentProtectionServices
{
    /// <summary>
    /// Data Protection with its key ring in <see cref="DeployOptions.KeyDirectory"/> (a host directory, owner-only, NOT in the database: a database backup alone must never be
    /// able to open the environments). The application name is fixed so that keys keep working if the binary is moved.
    /// </summary>
    public static IServiceCollection AddDeployEnvironmentProtection(this IServiceCollection services)
    {
        services.AddDataProtection().SetApplicationName("awid-deploy");
        services.AddOptions<KeyManagementOptions>().Configure<IOptions<DeployOptions>, ILoggerFactory>((keys, deploy, loggers) =>
            keys.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(deploy.Value.KeyDirectory), loggers));
        services.AddSingleton<IEnvironmentProtector, DataProtectionEnvironmentProtector>();
        return services;
    }
}
