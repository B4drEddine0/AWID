using Microsoft.Extensions.Configuration;

namespace Awid.Deploy;

/// <summary>
/// Reads systemd credentials (<c>LoadCredential=</c> in the unit) into configuration, so that the Deploy API's secrets (the Core service secret, the database connection string
/// with its password) never sit in an environment file, a command line or the process environment. systemd shows each credential to the service only, as a file in
/// <c>$CREDENTIALS_DIRECTORY</c>. The file NAME is the configuration key with ":" written as "__" (the same convention as environment variables), for example
/// a credential called <c>Deploy__DeployCoreServiceSecret</c> becomes <c>Deploy:DeployCoreServiceSecret</c>.
///
/// Rules: the directory is trusted only when systemd names it (no directory, no credentials: development and tests keep using normal configuration); a named directory that does not
/// exist is an error (the contract with systemd is broken, and starting with a missing secret is worse than not starting); the value is the file content without its trailing line
/// break (an editor or <c>echo</c> adds one, and a line break in a Bearer header is an error); credentials are added last, so they win over any other source.
/// </summary>
public static class SystemdCredentials
{
    public static IConfigurationBuilder AddSystemdCredentials(this IConfigurationBuilder builder, string? directory)
    {
        if (string.IsNullOrEmpty(directory)) return builder;
        builder.Add(new Source(directory));
        return builder;
    }

    private sealed class Source(string directory) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(directory);
    }

    private sealed class Provider(string directory) : ConfigurationProvider
    {
        public override void Load()
        {
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"CREDENTIALS_DIRECTORY names '{directory}', which does not exist. The unit's LoadCredential= lines could not be applied.");

            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith('.')) continue;
                data[name.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal)] = File.ReadAllText(path).TrimEnd('\r', '\n');
            }
            Data = data;
        }
    }
}
