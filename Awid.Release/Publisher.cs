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
    Uri? PublicBaseUrl = null);

public enum LatestOutcome { Updated, KeptNewer, SkippedPrerelease, AlreadyCurrent }

public sealed record PublishResult(SemVer Version, IReadOnlyList<string> Created, IReadOnlyList<string> AlreadyPresent, LatestOutcome Latest);

/// <summary>
/// Publishes one release to the distribution container:
/// <list type="number">
/// <item>Checks the release files before anything is uploaded (archive, checksum, installer).</item>
/// <item>Uploads the versioned files under v/&lt;version&gt;/, never replacing one that exists with different bytes.</item>
/// <item>Downloads every file back anonymously (and through awid.dev, if given) and checks it.</item>
/// <item>Only then, and only for a stable release newer than the current one, replaces install.ps1 and, last,
/// latest.json, each guarded by the ETag it was read with.</item>
/// </list>
/// A failure at any step leaves latest.json as it was, so visitors never see a release that is incomplete.
/// </summary>
public sealed partial class Publisher(BlobContainer container, Action<string>? log = null)
{
    public const string LatestName = "latest.json";
    public const string InstallerName = "install.ps1";
    private const string Immutable = "public, max-age=31536000, immutable";
    private const string Fresh = "no-cache";

    [GeneratedRegex(@"^([0-9a-f]{64}) [ *]?(\S+)\s*$")]
    private static partial Regex ChecksumLine();

    private readonly Action<string> _log = log ?? (_ => { });

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct = default)
    {
        var version = SemVer.Parse(request.Version);
        if (request.Tag != $"v{version}") throw new ReleaseException($"Tag '{request.Tag}' does not match version {version}.");

        // 1. Check everything locally first: a broken release uploads nothing.
        var archiveName = $"awid-{version}-win-x64.zip";
        var archive = ReadRequired(request.DistDirectory, archiveName);
        var checksum = ReadRequired(request.DistDirectory, archiveName + ".sha256");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
        var line = ChecksumLine().Match(Encoding.ASCII.GetString(checksum).Split('\n')[0]);
        if (!line.Success || line.Groups[2].Value != archiveName) throw new ReleaseException($"{archiveName}.sha256 is not in the expected format.");
        if (line.Groups[1].Value != sha256) throw new ReleaseException($"{archiveName} does not match its .sha256 file.");
        AssertOnlyAwidExe(archive, archiveName);
        var installer = File.Exists(request.InstallerPath) ? File.ReadAllBytes(request.InstallerPath) : throw new ReleaseException($"{request.InstallerPath} was not found.");
        if (installer.Length == 0 || installer.Any(b => b >= 0x80)) throw new ReleaseException("install.ps1 must be non-empty ASCII (Windows PowerShell reads it with the ANSI code page).");

        var manifest = new ReleaseManifest(ReleaseManifest.CurrentSchema, version.Text, request.Tag, version.IsPrerelease,
            [new ReleaseFile(archiveName, "windows", "x64", archive.LongLength, sha256)]);
        var manifestJson = manifest.ToJson();

        // 2. Versioned files: create-only. The manifest goes last, so a version directory with a manifest is complete.
        var prefix = $"v/{version}/";
        var versioned = new (string Name, byte[] Data, string Type)[]
        {
            (prefix + archiveName, archive, "application/zip"),
            (prefix + archiveName + ".sha256", checksum, "text/plain; charset=utf-8"),
            (prefix + InstallerName, installer, "text/plain; charset=utf-8"),
            (prefix + "manifest.json", manifestJson, "application/json"),
        };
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

        // 4. latest.json (and the stable install.ps1) move forward only, to a newer stable release.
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

    private static void AssertOnlyAwidExe(byte[] archive, string name)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
            if (zip.Entries.Count != 1 || zip.Entries[0].FullName != "awid.exe" || zip.Entries[0].Length == 0)
                throw new ReleaseException($"{name} must contain exactly awid.exe (install.ps1 refuses anything else).");
        }
        catch (InvalidDataException)
        {
            throw new ReleaseException($"{name} is not a valid zip archive.");
        }
    }

    private static Uri WithSlash(Uri u) => u.AbsoluteUri.EndsWith('/') ? u : new Uri(u.AbsoluteUri + "/");
}
