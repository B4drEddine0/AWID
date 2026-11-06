using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Awid.Release;

public sealed record PublishRequest(
    string Version,
    string Tag,
    string DistDirectory,
    string InstallerPath,
    string? PosixInstallerPath = null,
    Uri? PublicBaseUrl = null);

public enum LatestOutcome { Updated, KeptNewer, SkippedPrerelease, AlreadyCurrent }

public sealed record PublishResult(SemVer Version, IReadOnlyList<string> Created, IReadOnlyList<string> AlreadyPresent, LatestOutcome Latest);

/// <summary>
/// Publishes one release to the distribution container:
/// <list type="number">
/// <item>Checks the release files before anything is uploaded (archives, checksums, installers).</item>
/// <item>Uploads the versioned files under v/&lt;version&gt;/, never replacing one that exists with different bytes.</item>
/// <item>Downloads every file back anonymously (and through awid.dev, if given) and checks it.</item>
/// <item>Only then, and only for a stable release newer than the current one, replaces the installers and, last,
/// latest.json, each guarded by the ETag it was read with.</item>
/// </list>
/// A failure at any step leaves latest.json as it was, so visitors never see a release that is incomplete.
/// </summary>
public sealed partial class Publisher(BlobContainer container, Action<string>? log = null)
{
    public const string LatestName = "latest.json";
    public const string InstallerName = "install.ps1";
    public const string PosixInstallerName = "install.sh";
    private const string Immutable = "public, max-age=31536000, immutable";
    private const string Fresh = "no-cache";

    [GeneratedRegex(@"^([0-9a-f]{64}) [ *]?(\S+)\s*$")]
    private static partial Regex ChecksumLine();

    private readonly Action<string> _log = log ?? (_ => { });

    private readonly record struct ArchiveEntry(string Name, byte[] Archive, byte[] Checksum, string MimeType, ReleaseFile Metadata);

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct = default)
    {
        var version = SemVer.Parse(request.Version);
        if (request.Tag != $"v{version}") throw new ReleaseException($"Tag '{request.Tag}' does not match version {version}.");

        // 1. Check everything locally first: a broken release uploads nothing.
        var archiveNames = FindArchiveNames(request.DistDirectory, version);
        if (archiveNames.Count == 0)
            throw new ReleaseException($"No awid-{version}-*.zip or awid-{version}-*.tar.gz files found in '{request.DistDirectory}'.");

        var archives = new List<ArchiveEntry>();
        foreach (var archiveName in archiveNames)
        {
            var archive = ReadRequired(request.DistDirectory, archiveName);
            var checksum = ReadRequired(request.DistDirectory, archiveName + ".sha256");
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
            var line = ChecksumLine().Match(Encoding.ASCII.GetString(checksum).Split('\n')[0]);
            if (!line.Success || line.Groups[2].Value != archiveName) throw new ReleaseException($"{archiveName}.sha256 is not in the expected format.");
            if (line.Groups[1].Value != sha256) throw new ReleaseException($"{archiveName} does not match its .sha256 file.");
            AssertArchiveContainsOnlyBinary(archive, archiveName);
            var (os, arch) = ParsePlatform(archiveName, version);
            var mimeType = archiveName.EndsWith(".tar.gz") ? "application/gzip" : "application/zip";
            archives.Add(new ArchiveEntry(archiveName, archive, checksum, mimeType,
                new ReleaseFile(archiveName, os, arch, archive.LongLength, sha256)));
        }

        var installer = ReadRequiredInstaller(request.InstallerPath, "install.ps1 must be non-empty ASCII (Windows PowerShell reads it with the ANSI code page).");
        byte[]? posixInstaller = request.PosixInstallerPath is null ? null
            : ReadRequiredInstaller(request.PosixInstallerPath, "install.sh must be non-empty ASCII.");

        var manifest = new ReleaseManifest(ReleaseManifest.CurrentSchema, version.Text, request.Tag, version.IsPrerelease,
            archives.Select(a => a.Metadata).ToList());
        var manifestJson = manifest.ToJson();

        // 2. Versioned files: archives first (in name order), then installers, then manifest last so a version
        //    directory with a manifest is always complete.
        var prefix = $"v/{version}/";
        var versioned = new List<(string Name, byte[] Data, string Type)>();
        foreach (var entry in archives)
        {
            versioned.Add((prefix + entry.Name, entry.Archive, entry.MimeType));
            versioned.Add((prefix + entry.Name + ".sha256", entry.Checksum, "text/plain; charset=utf-8"));
        }
        versioned.Add((prefix + InstallerName, installer, "text/plain; charset=utf-8"));
        if (posixInstaller is not null) versioned.Add((prefix + PosixInstallerName, posixInstaller, "text/plain; charset=utf-8"));
        versioned.Add((prefix + "manifest.json", manifestJson, "application/json"));

        var created = new List<string>();
        var present = new List<string>();
        foreach (var (name, data, type) in versioned)
        {
            if (await container.CreateAsync(name, data, type, Immutable, ct)) { created.Add(name); _log($"Uploaded {name}"); continue; }
            var existing = await container.GetAsync(name, ct) ?? throw new ReleaseException($"{name} exists but could not be read.");
            if (!existing.Data.AsSpan().SequenceEqual(data)) throw new ReleaseException($"{name} is already published with different content. Published files are never replaced; nothing else was changed.");
            present.Add(name);
            _log($"Already published, identical: {name}");
        }

        // 3. Read every file back the way visitors will.
        foreach (var (name, data, _) in versioned)
        {
            await VerifyAsync(container.UrlOf(name), null, name, data, ct);
            if (request.PublicBaseUrl is not null) await VerifyAsync(new Uri(WithSlash(request.PublicBaseUrl), name), null, name, data, ct);
        }

        // 4. latest.json (and the stable installers) move forward only, to a newer stable release.
        if (version.IsPrerelease)
        {
            _log($"{version} is a prerelease: latest.json is not changed.");
            return new PublishResult(version, created, present, LatestOutcome.SkippedPrerelease);
        }

        var current = await container.GetAsync(LatestName, ct);
        if (current is not null)
        {
            var currentManifest = ReleaseManifest.TryRead(current.Data) ?? throw new ReleaseException("The published latest.json is not a valid manifest; fix it by hand before publishing.");
            var order = version.CompareTo(SemVer.Parse(currentManifest.Version));
            if (order < 0)
            {
                _log($"latest.json stays at {currentManifest.Version}, which is newer than {version}.");
                return new PublishResult(version, created, present, LatestOutcome.KeptNewer);
            }
            if (order == 0)
            {
                if (!current.Data.AsSpan().SequenceEqual(manifestJson)) throw new ReleaseException($"latest.json already names {version} with different content.");
                _log($"latest.json already names {version}.");
                return new PublishResult(version, created, present, LatestOutcome.AlreadyCurrent);
            }
        }

        var currentInstaller = await container.GetAsync(InstallerName, ct);
        if (!await container.ReplaceAsync(InstallerName, installer, "text/plain; charset=utf-8", Fresh, currentInstaller?.ETag, ct))
            throw new ReleaseException("install.ps1 changed while publishing; run the publish again.");
        if (posixInstaller is not null)
        {
            var currentPosixInstaller = await container.GetAsync(PosixInstallerName, ct);
            if (!await container.ReplaceAsync(PosixInstallerName, posixInstaller, "text/plain; charset=utf-8", Fresh, currentPosixInstaller?.ETag, ct))
                throw new ReleaseException("install.sh changed while publishing; run the publish again.");
        }
        if (!await container.ReplaceAsync(LatestName, manifestJson, "application/json", Fresh, current?.ETag, ct))
            throw new ReleaseException("latest.json changed while publishing; run the publish again.");
        await VerifyAsync(container.UrlOf(LatestName), null, LatestName, manifestJson, ct);
        _log($"latest.json now names {version}.");
        return new PublishResult(version, created, present, LatestOutcome.Updated);
    }

    private async Task VerifyAsync(Uri url, string? token, string name, byte[] expected, CancellationToken ct)
    {
        var got = await container.GetAsync(url, token, ct) ?? throw new ReleaseException($"{name} is not publicly readable at {url.GetLeftPart(UriPartial.Path)}.");
        if (!got.Data.AsSpan().SequenceEqual(expected)) throw new ReleaseException($"{name} read back from {url.Host} does not match what was uploaded.");
    }

    private static byte[] ReadRequired(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        if (!File.Exists(path)) throw new ReleaseException($"The release is incomplete: {name} is missing.");
        var data = File.ReadAllBytes(path);
        if (data.Length == 0) throw new ReleaseException($"The release is incomplete: {name} is empty.");
        return data;
    }

    private static byte[] ReadRequiredInstaller(string path, string asciiReason)
    {
        if (!File.Exists(path)) throw new ReleaseException($"{path} was not found.");
        var data = File.ReadAllBytes(path);
        if (data.Length == 0 || data.Any(b => b >= 0x80)) throw new ReleaseException(asciiReason);
        return data;
    }

    /// <summary>
    /// Discovers all awid-{version}-*.zip and awid-{version}-*.tar.gz files in the dist directory,
    /// sorted alphabetically so the manifest's files list is deterministic across repeated publishes.
    /// </summary>
    private static List<string> FindArchiveNames(string dir, SemVer version)
    {
        var prefix = $"awid-{version}-";
        return Directory.GetFiles(dir, $"{prefix}*.zip")
            .Concat(Directory.GetFiles(dir, $"{prefix}*.tar.gz"))
            .Select(Path.GetFileName)
            .OfType<string>()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Parses os and arch from an archive name of the form awid-{version}-{os}-{arch}.{ext}.
    /// The os RID prefix is mapped to conventional values: win→windows, linux→linux, osx→darwin.
    /// </summary>
    private static (string Os, string Arch) ParsePlatform(string archiveName, SemVer version)
    {
        var prefix = $"awid-{version}-";
        var suffix = archiveName[prefix.Length..];
        var ridPart = suffix.EndsWith(".tar.gz") ? suffix[..^".tar.gz".Length]
            : suffix.EndsWith(".zip") ? suffix[..^".zip".Length]
            : throw new ReleaseException($"Archive '{archiveName}' has an unsupported extension (expected .zip or .tar.gz).");
        var dash = ridPart.LastIndexOf('-');
        if (dash < 1) throw new ReleaseException($"Cannot parse os-arch from '{ridPart}' in '{archiveName}'.");
        var osRid = ridPart[..dash];
        var arch = ridPart[(dash + 1)..];
        if (string.IsNullOrEmpty(arch)) throw new ReleaseException($"Empty architecture in '{archiveName}'.");
        var os = osRid switch
        {
            "win" => "windows",
            "linux" => "linux",
            "osx" => "darwin",
            _ => throw new ReleaseException($"Unknown OS identifier '{osRid}' in '{archiveName}'.")
        };
        return (os, arch);
    }

    private static void AssertArchiveContainsOnlyBinary(byte[] archive, string archiveName)
    {
        if (archiveName.EndsWith(".tar.gz"))
            AssertTarGzContainsOnly(archive, archiveName, "awid");
        else
            AssertZipContainsOnly(archive, archiveName, "awid.exe");
    }

    private static void AssertZipContainsOnly(byte[] archive, string name, string expectedEntry)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
            if (zip.Entries.Count != 1 || zip.Entries[0].FullName != expectedEntry || zip.Entries[0].Length == 0)
                throw new ReleaseException($"{name} must contain exactly {expectedEntry} (install.ps1 refuses anything else).");
        }
        catch (InvalidDataException)
        {
            throw new ReleaseException($"{name} is not a valid zip archive.");
        }
    }

    private static void AssertTarGzContainsOnly(byte[] archive, string name, string expectedEntry)
    {
        try
        {
            using var gzip = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
            using var tar = new TarReader(gzip, leaveOpen: false);
            TarEntry? found = null;
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is TarEntryType.Directory) continue;
                if (found is not null)
                    throw new ReleaseException($"{name} must contain exactly {expectedEntry} (install.sh refuses anything else).");
                var rawName = entry.Name;
                // Reject absolute paths, path traversal, and Windows drive paths before any normalization.
                if (rawName.StartsWith('/') || rawName.StartsWith('\\'))
                    throw new ReleaseException($"{name} contains an absolute-path entry '{rawName}'. The archive is rejected.");
                if (rawName.Split('/', '\\').Any(c => c == ".."))
                    throw new ReleaseException($"{name} contains a path-traversal entry '{rawName}'. The archive is rejected.");
                if (rawName.Length >= 2 && char.IsAsciiLetter(rawName[0]) && rawName[1] == ':')
                    throw new ReleaseException($"{name} contains a Windows drive-path entry '{rawName}'. The archive is rejected.");
                // Accept ./awid (common tar convention) and awid (bare name).
                var entryName = rawName.TrimStart('.').TrimStart('/');
                if (entryName != expectedEntry)
                    throw new ReleaseException($"{name} contains '{rawName}' instead of {expectedEntry}.");
                if (entry.Length == 0)
                    throw new ReleaseException($"{name} contains an empty {expectedEntry}.");
                if (!entry.Mode.HasFlag(UnixFileMode.UserExecute))
                    throw new ReleaseException($"{expectedEntry} in {name} does not have the user execute permission bit set.");
                found = entry;
            }
            if (found is null)
                throw new ReleaseException($"{name} must contain exactly {expectedEntry} (install.sh refuses anything else).");
        }
        catch (InvalidDataException)
        {
            throw new ReleaseException($"{name} is not a valid gzip/tar archive.");
        }
    }

    private static Uri WithSlash(Uri u) => u.AbsoluteUri.EndsWith('/') ? u : new Uri(u.AbsoluteUri + "/");
}
