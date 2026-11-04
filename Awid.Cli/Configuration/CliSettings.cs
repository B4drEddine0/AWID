using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Awid.Cli.Configuration;

/// <summary>Persisted, non-secret CLI settings (config.json in the AWID config directory).</summary>
public sealed class CliConfig
{
    public string? Gateway { get; set; }
}

/// <summary>Locations and persistence of CLI settings and the stored credential.</summary>
public sealed class CliSettings
{
    /// <summary>The production gateway. Local development overrides it with --gateway, AWID_GATEWAY or the config file.</summary>
    public const string DefaultGateway = "https://awid.dev";

    /// <summary>Environment variables are read as AWID_&lt;name&gt;, then as the older MYTUNNEL_&lt;name&gt;.</summary>
    public const string EnvironmentPrefix = "AWID_";
    public const string LegacyEnvironmentPrefix = "MYTUNNEL_";

    private const string ConfigFileName = "config.json";
    private const string WindowsCredentialFileName = "credentials.bin";
    private const string CredentialFileName = "credentials";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Func<string, string?> _environment;

    public CliSettings(string? directory = null, Func<string, string?>? environment = null)
    {
        _environment = environment ?? Environment.GetEnvironmentVariable;
        if (directory is null)
        {
            if (Variable("CONFIG_DIR") is { } custom)
            {
                directory = custom.Value;
            }
            else
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                directory = Path.Combine(appData, "AWID");
                LegacyDirectory = Path.Combine(appData, "MyTunnel");
            }
        }

        Directory = directory;
        Credentials = OperatingSystem.IsWindows()
            ? new DpapiCredentialStore(Path.Combine(Directory, WindowsCredentialFileName))
            : new FileCredentialStore(Path.Combine(Directory, CredentialFileName));
    }

    public string Directory { get; }

    /// <summary>
    /// Where the CLI kept its files before the AWID rename (%APPDATA%\MyTunnel), or null when the configuration
    /// directory was chosen explicitly. Only read by <see cref="MigrateLegacySettings"/>; never written.
    /// </summary>
    public string? LegacyDirectory { get; init; }

    public string ConfigPath => Path.Combine(Directory, ConfigFileName);

    public ICredentialStore Credentials { get; }

    /// <summary>The access token file left in <see cref="LegacyDirectory"/>, if there is one.</summary>
    public string? LegacyCredentialPath =>
        LegacyDirectory is null
            ? null
            : new[] { WindowsCredentialFileName, CredentialFileName }
                .Select(name => Path.Combine(LegacyDirectory, name))
                .FirstOrDefault(File.Exists);

    /// <summary>
    /// Copies config.json and the stored credential from <see cref="LegacyDirectory"/> once, when the AWID
    /// directory does not exist yet. An existing AWID directory is never changed, so a token removed with
    /// 'awid logout' cannot come back, and the old directory is never changed or deleted. The files are copied
    /// into a temporary sibling directory that is then renamed, so a failed copy leaves nothing behind and is
    /// retried on the next run. The DPAPI-protected token stays readable because it is bound to the Windows
    /// user, not to its path. Returns a message for the user, or null when there was nothing to do.
    /// </summary>
    public string? MigrateLegacySettings()
    {
        if (LegacyDirectory is null || System.IO.Directory.Exists(Directory) || !System.IO.Directory.Exists(LegacyDirectory))
        {
            return null;
        }

        var files = new[] { ConfigFileName, WindowsCredentialFileName, CredentialFileName }
            .Where(name => File.Exists(Path.Combine(LegacyDirectory, name)))
            .ToArray();
        if (files.Length == 0)
        {
            return null;
        }

        var staging = $"{Directory}.migrating-{Guid.NewGuid():N}";
        try
        {
            System.IO.Directory.CreateDirectory(staging);
            foreach (var name in files)
            {
                var copy = Path.Combine(staging, name);
                File.Copy(Path.Combine(LegacyDirectory, name), copy);
                if (name == CredentialFileName && !OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }

            System.IO.Directory.Move(staging, Directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                System.IO.Directory.Delete(staging, recursive: true);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            // Another awid process may have migrated at the same moment.
            return System.IO.Directory.Exists(Directory)
                ? null
                : $"Could not copy your MyTunnel settings from {LegacyDirectory} ({ex.Message}). They were left in place and will be copied the next time you run awid.";
        }

        return $"Copied your MyTunnel settings and sign-in from {LegacyDirectory} to {Directory}. "
            + "The old folder was left unchanged; delete it once you no longer use MyTunnel.";
    }

    public CliConfig LoadConfig()
    {
        if (!File.Exists(ConfigPath))
        {
            return new CliConfig();
        }

        try
        {
            return JsonSerializer.Deserialize<CliConfig>(File.ReadAllText(ConfigPath), JsonOptions) ?? new CliConfig();
        }
        catch (JsonException)
        {
            return new CliConfig();
        }
    }

    public void SaveConfig(CliConfig config)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, JsonOptions));
    }

    /// <summary>Resolution order: command-line option, AWID_GATEWAY (or MYTUNNEL_GATEWAY), config file, then <see cref="DefaultGateway"/>.</summary>
    public (string Value, string Source) ResolveGateway(string? optionValue)
    {
        if (!string.IsNullOrWhiteSpace(optionValue))
        {
            return (optionValue, "--gateway option");
        }

        if (Variable("GATEWAY") is { } fromEnv)
        {
            return fromEnv;
        }

        if (LoadConfig().Gateway is { Length: > 0 } fromConfig)
        {
            return (fromConfig, ConfigPath);
        }

        return (DefaultGateway, "default");
    }

    /// <summary>Resolution order: command-line option, AWID_TOKEN (or MYTUNNEL_TOKEN), stored credential.</summary>
    public (string? Value, string Source) ResolveToken(string? optionValue)
    {
        if (!string.IsNullOrEmpty(optionValue))
        {
            return (optionValue, "--token option");
        }

        if (Variable("TOKEN") is { } fromEnv)
        {
            return fromEnv;
        }

        return Credentials.Load() is { } stored ? (stored, Credentials.Description) : (null, "none");
    }

    /// <summary>A non-empty AWID_&lt;name&gt;, else a non-empty MYTUNNEL_&lt;name&gt;, with the variable that supplied it.</summary>
    private (string Value, string Source)? Variable(string name)
    {
        foreach (var variable in new[] { EnvironmentPrefix + name, LegacyEnvironmentPrefix + name })
        {
            if (_environment(variable) is { Length: > 0 } value)
            {
                return (value, variable);
            }
        }

        return null;
    }
}

public interface ICredentialStore
{
    string Description { get; }

    string? Load();

    void Save(string token);

    bool Delete();
}

/// <summary>Encrypts the token with Windows DPAPI, so only the current Windows user can decrypt it.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiCredentialStore(string path) : ICredentialStore
{
    // Kept from before the AWID rename: tokens stored by earlier versions (and copied from %APPDATA%\MyTunnel)
    // can only be decrypted with the same entropy.
    private static readonly byte[] Entropy = "MyTunnel.Cli.Credential.v1"u8.ToArray();

    public string Description => $"{path} (DPAPI, current user)";

    public string? Load()
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Save(string token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
    }

    public bool Delete()
    {
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }
}

/// <summary>Non-Windows fallback: a file readable only by the owner (mode 0600).</summary>
public sealed class FileCredentialStore(string path) : ICredentialStore
{
    public string Description => $"{path} (owner-only file)";

    public string? Load() => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

    public void Save(string token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        if (!OperatingSystem.IsWindows())
        {
            // UnixCreateMode applies only to new files; tighten an existing file before writing the token.
            File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        stream.Write(Encoding.UTF8.GetBytes(token));
    }

    public bool Delete()
    {
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }
}
