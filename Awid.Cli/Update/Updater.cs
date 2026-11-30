using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Awid.Cli.Update;

/// <summary>A release as <c>latest.json</c> or <c>v/&lt;version&gt;/manifest.json</c> describes it (written by <c>Awid.Release</c>; see docs/distribution.md).</summary>
public sealed record ReleaseManifestDto(
    [property: JsonPropertyName("schema")] int Schema,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("tag")] string? Tag,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("files")] IReadOnlyList<ReleaseFileDto>? Files);

public sealed record ReleaseFileDto(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("os")] string? Os,
    [property: JsonPropertyName("arch")] string? Arch,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string? Sha256);

/// <summary>A failure the user is told about in plain words; <see cref="NothingChanged"/> says whether the installed CLI is exactly as it was.</summary>
public sealed class UpdateException(string message, bool nothingChanged = true, Exception? inner = null) : Exception(message, inner)
{
    public bool NothingChanged { get; } = nothingChanged;
}

/// <summary>What a release offers for this machine, after its manifest was checked.</summary>
public sealed record ReleaseCandidate(ReleaseVersion Version, string ArchiveName, long Size, string Sha256);

/// <summary>
/// Finds, downloads, verifies and installs AWID CLI releases from the official release source (<c>https://awid.dev/releases</c>, the files the installers use). No account,
/// token or Deploy API is involved.
///
/// SAFETY. Every URL is built here from the fixed base, the version and the file name (nothing in a manifest can redirect a download). An archive is accepted only when its size and
/// SHA-256 match the manifest AND its published <c>.sha256</c> file (the releases carry no signatures yet; see docs/distribution.md, "Integrity"); it must contain exactly the CLI
/// executable. Nothing downloaded is ever run before that check. The verified executable is run once with <c>--version</c> and must report the expected version. Only then is
/// the installed executable replaced, in the same folder: the new file is written next to it, the current one is renamed to <c>.old</c> (kept as the previous version), and the
/// new one takes its name. Any failure from there on puts the previous executable back. Temporary files are removed whatever happens.
/// </summary>
public sealed partial class Updater(HttpClient http, Uri releasesBase, UpdatePlatform platform, TextWriter progress, Func<string, CancellationToken, Task<string?>>? reportedVersion = null)
{
    /// <summary>The official release source (the same as install.ps1 and install.sh).</summary>
    public static readonly Uri OfficialReleases = new("https://awid.dev/releases/");

    /// <summary>How long a small request (a manifest, a checksum file) may take; the archive download has the client's own, longer limit.</summary>
    public static readonly TimeSpan SmallRequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The largest archive accepted (a release is about 30 MB).</summary>
    public const long MaxArchiveBytes = 300L * 1024 * 1024;

    private readonly Func<string, CancellationToken, Task<string?>> _reportedVersion = reportedVersion ?? RunVersionAsync;

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^([0-9a-fA-F]{64}) [ *]?(\S+)\s*$")]
    private static partial Regex ChecksumLine();

    // ---- what is published ----------------------------------------------------------------------------------------------------------------------

    /// <summary>The release to install: the newest stable one (<paramref name="requested"/> null) or the requested version. Throws <see cref="UpdateException"/>.</summary>
    public async Task<ReleaseCandidate> FindAsync(ReleaseVersion? requested, CancellationToken ct)
    {
        var path = requested is null ? "latest.json" : $"v/{requested}/manifest.json";
        byte[] body;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SmallRequestTimeout);
        try
        {
            using var response = await http.GetAsync(new Uri(releasesBase, path), limit.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new UpdateException(requested is null ? "The release source has no latest release yet." : $"There is no AWID release {requested}.");
            if (!response.IsSuccessStatusCode)
                throw new UpdateException($"The release source answered {(int)response.StatusCode}. Try again later.");
            body = await response.Content.ReadAsByteArrayAsync(limit.Token);
        }
        catch (HttpRequestException ex) { throw new UpdateException($"The release source could not be reached ({ex.Message}). Check your connection and try again.", true, ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new UpdateException("The release source did not answer in time. Try again later.", true, ex); }

        ReleaseManifestDto? manifest;
        try { manifest = JsonSerializer.Deserialize<ReleaseManifestDto>(body); }
        catch (JsonException ex) { throw new UpdateException("The release information could not be read.", true, ex); }

        if (manifest is not { Schema: 1, Files: not null } || !ReleaseVersion.TryParse(manifest.Version, out var version) || manifest.Version!.StartsWith('v'))
            throw new UpdateException("The release information is not in a format this CLI understands. Install the latest version with the installer (https://awid.dev/docs/installation).");
        if (requested is not null && version.CompareTo(requested) != 0)
            throw new UpdateException($"Asked for {requested}, but the release source described {version}. Nothing was installed.");
        if (requested is null && (manifest.Prerelease || version.IsPrerelease))
            throw new UpdateException("The latest release is marked as a prerelease, which is never installed without --version. Nothing was installed.");

        var archive = platform.ArchiveName(version.Text);
        var file = manifest.Files.SingleOrDefault(f => string.Equals(f.Name, archive, StringComparison.Ordinal));
        if (file is null || file.Os != platform.Os || file.Arch != platform.Arch)
            throw new UpdateException($"Release {version} has no build for this machine ({platform.Rid}).");
        if (file.Sha256 is null || !Sha256Pattern().IsMatch(file.Sha256) || file.Size is <= 0 or > MaxArchiveBytes)
            throw new UpdateException($"The release information for {archive} is incomplete. Nothing was installed.");
        return new ReleaseCandidate(version, archive, file.Size, file.Sha256);
    }

    // ---- download and verify ----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Downloads the archive and its <c>.sha256</c> into <paramref name="work"/> and checks both against the manifest. Returns the archive's path. Nothing is run or installed here.
    /// </summary>
    public async Task<string> DownloadAndVerifyAsync(ReleaseCandidate release, string work, CancellationToken ct)
    {
        var baseUri = new Uri(releasesBase, $"v/{release.Version}/");
        var checksumText = await GetTextAsync(new Uri(baseUri, release.ArchiveName + ".sha256"), ct);
        var match = ChecksumLine().Match(checksumText.Split('\n')[0]);
        if (!match.Success || match.Groups[2].Value != release.ArchiveName)
            throw new UpdateException($"The checksum file of {release.ArchiveName} is not in the expected format. Nothing was installed.");
        if (!string.Equals(match.Groups[1].Value.ToLowerInvariant(), release.Sha256, StringComparison.Ordinal))
            throw new UpdateException($"The published checksums of {release.ArchiveName} disagree. Nothing was installed.");

        var archivePath = Path.Combine(work, release.ArchiveName);
        progress.WriteLine($"Downloading {release.ArchiveName} ({release.Size / 1024.0 / 1024.0:0.0} MB)...");
        try
        {
            using var response = await http.GetAsync(new Uri(baseUri, release.ArchiveName), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) throw new UpdateException($"The download of {release.ArchiveName} failed ({(int)response.StatusCode}). Nothing was installed.");
            if (response.Content.Headers.ContentLength is { } announced && announced != release.Size)
                throw new UpdateException($"The download of {release.ArchiveName} has the wrong size ({announced} instead of {release.Size} bytes). Nothing was installed.");

            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long total = 0;
            var lastReported = -1;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > release.Size) throw new UpdateException($"The download of {release.ArchiveName} is larger than published. Nothing was installed.");
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                var percent = (int)(total * 100 / release.Size);
                if (percent / 25 > lastReported) { lastReported = percent / 25; progress.WriteLine($"  {percent}%"); }
            }
            if (total != release.Size)
                throw new UpdateException($"The download of {release.ArchiveName} was interrupted ({total} of {release.Size} bytes). Nothing was installed; run 'awid update' again.");
        }
        catch (HttpRequestException ex) { throw new UpdateException($"The download was interrupted ({ex.Message}). Nothing was installed; run 'awid update' again.", true, ex); }
        catch (IOException ex) when (ex is not FileNotFoundException) { throw new UpdateException($"The download was interrupted ({ex.Message}). Nothing was installed; run 'awid update' again.", true, ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new UpdateException("The download did not finish in time. Nothing was installed; run 'awid update' again.", true, ex); }

        if (!string.Equals(await Sha256OfAsync(archivePath, ct), release.Sha256, StringComparison.Ordinal))
            throw new UpdateException($"The SHA-256 checksum of {release.ArchiveName} does not match the published one. The download was discarded and nothing was installed.");
        progress.WriteLine("Checksum verified (SHA-256).");
        return archivePath;
    }

    private async Task<string> GetTextAsync(Uri uri, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SmallRequestTimeout);
        try
        {
            using var response = await http.GetAsync(uri, limit.Token);
            if (!response.IsSuccessStatusCode) throw new UpdateException($"{uri.Segments[^1]} could not be downloaded ({(int)response.StatusCode}). Nothing was installed.");
            var bytes = await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (bytes.Length > 4096) throw new UpdateException($"{uri.Segments[^1]} is not a checksum file. Nothing was installed.");
            return System.Text.Encoding.ASCII.GetString(bytes);
        }
        catch (HttpRequestException ex) { throw new UpdateException($"The release source could not be reached ({ex.Message}). Nothing was installed.", true, ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new UpdateException("The release source did not answer in time. Nothing was installed.", true, ex); }
    }

    public static async Task<string> Sha256OfAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    /// <summary>
    /// Takes the executable out of a VERIFIED archive into <paramref name="destination"/>. The archive must hold exactly one regular file, the executable, at its root (no paths,
    /// links or other files), as the release workflow builds it.
    /// </summary>
    public string Extract(string archivePath, string destination)
    {
        var target = Path.Combine(destination, platform.ExecutableName);
        if (platform.ArchiveExtension == ".zip")
        {
            using var zip = ZipFile.OpenRead(archivePath);
            if (zip.Entries.Count != 1 || zip.Entries[0].FullName != platform.ExecutableName)
                throw new UpdateException($"The release archive does not contain just {platform.ExecutableName}. Nothing was installed.");
            if (zip.Entries[0].Length > MaxArchiveBytes * 4) throw new UpdateException("The executable in the release archive is too large. Nothing was installed.");
            zip.Entries[0].ExtractToFile(target, overwrite: false);
            return target;
        }

        using var file = File.OpenRead(archivePath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var entry = tar.GetNextEntry();
        if (entry is null || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.Name != platform.ExecutableName || entry.Length > MaxArchiveBytes * 4)
            throw new UpdateException($"The release archive does not contain just {platform.ExecutableName}. Nothing was installed.");
        entry.ExtractToFile(target, overwrite: false);
        if (tar.GetNextEntry() is not null)
            throw new UpdateException($"The release archive does not contain just {platform.ExecutableName}. Nothing was installed.");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return target;
    }

    /// <summary>The version an executable reports with <c>--version</c> ("awid 0.2.0 (protocol 1)" -> "0.2.0"), or null. Run only on a verified executable.</summary>
    public async Task<string?> VersionOfAsync(string executable, CancellationToken ct) => ParseVersionOutput(await _reportedVersion(executable, ct));

    public static string? ParseVersionOutput(string? output)
    {
        if (output is null) return null;
        var line = output.Trim().Split('\n')[0].Trim();
        if (!line.StartsWith("awid ", StringComparison.Ordinal)) return null;
        var version = line[5..].Split(' ')[0];
        return ReleaseVersion.TryParse(version, out _) ? version : null;
    }

    private static async Task<string?> RunVersionAsync(string executable, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("--version");
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode == 0 ? await output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // ---- install ------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Fails with the reason when the folder of <paramref name="executable"/> cannot be written (permissions): checked BEFORE anything is downloaded.</summary>
    public static void EnsureWritable(string executable)
    {
        var dir = Path.GetDirectoryName(executable)!;
        var probe = Path.Combine(dir, $".awid-update-probe-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new UpdateException($"This account cannot write to {dir}, so the CLI there cannot be updated ({ex.Message}). Nothing was changed. Update it with the account that installed it, or run the installer again.", true, ex);
        }
        finally
        {
            try { File.Delete(probe); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Holds the install folder for this update: two <c>awid update</c> runs on one installation never interleave (the second is told and changes nothing). The lock file is
    /// removed when it is released.
    /// </summary>
    public static IDisposable LockFolder(string executable)
    {
        var path = Path.Combine(Path.GetDirectoryName(executable)!, ".awid-update.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException ex) { throw new UpdateException("Another 'awid update' of this installation is running. Nothing was changed; wait for it to finish.", true, ex); }
    }

    /// <summary>The previous version, kept next to the executable after an update (and restored when an update fails).</summary>
    public static string BackupPath(string executable) => executable + ".old";

    /// <summary>
    /// Replaces <paramref name="executable"/> with the verified <paramref name="staged"/> one, which must report <paramref name="expectedVersion"/> once in place. On ANY failure the
    /// previous executable is put back and <see cref="UpdateException"/> says so; if even that fails, it says where the previous version is.
    /// </summary>
    public async Task ReplaceAsync(string executable, string staged, string expectedVersion, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(executable)!;
        var incoming = Path.Combine(dir, $".{Path.GetFileName(executable)}.new-{Guid.NewGuid():N}");
        var backup = BackupPath(executable);
        var expectedHash = await Sha256OfAsync(staged, ct);

        try
        {
            // 1. The new executable next to the old one (same folder, so the swap below is a rename), with the old one's permissions.
            File.Copy(staged, incoming, overwrite: false);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(incoming, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute); }
                catch (IOException) { File.SetUnixFileMode(incoming, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute); }
            }
            if (!string.Equals(await Sha256OfAsync(incoming, CancellationToken.None), expectedHash, StringComparison.Ordinal))
                throw new UpdateException("The copy of the new executable is not identical to the verified one. Nothing was changed.");

            // 2. The previous backup goes (it is not running: the running executable is the current one).
            if (File.Exists(backup))
            {
                try { File.Delete(backup); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new UpdateException($"The previous backup {backup} cannot be removed ({ex.Message}). Nothing was changed; delete it and try again.", true, ex); }
            }
        }
        catch (Exception ex) when (ex is not UpdateException)
        {
            TryDelete(incoming);
            throw new UpdateException($"The new executable could not be written next to the current one ({ex.Message}). Nothing was changed.", true, ex);
        }
        catch
        {
            TryDelete(incoming);
            throw;
        }

        // 3. The swap: the current executable becomes the backup (a running executable can be renamed, also on Windows), the new one takes its name.
        try
        {
            File.Move(executable, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(incoming);
            throw new UpdateException($"{executable} could not be renamed ({ex.Message}). Nothing was changed.", true, ex);
        }

        try
        {
            File.Move(incoming, executable);
            var reported = await VersionOfAsync(executable, CancellationToken.None);
            if (reported != expectedVersion)
                throw new UpdateException($"The installed executable reports {(reported ?? "no version")} instead of {expectedVersion}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UpdateException)
        {
            // 4. Roll back: the previous executable takes its name again.
            var restored = Restore(executable, backup, incoming);
            throw restored
                ? new UpdateException($"The update could not be completed ({ex.Message}). The previous version was restored and is the one installed.", true, ex)
                : new UpdateException($"The update failed ({ex.Message}) and the previous version could not be put back automatically: it is {backup}. Rename it to {executable}, or run the installer again.", false, ex);
        }
    }

    private static bool Restore(string executable, string backup, string incoming)
    {
        try
        {
            if (File.Exists(executable))
            {
                var failed = executable + ".failed";
                TryDelete(failed);
                File.Move(executable, failed);
                TryDelete(failed);
            }
            File.Move(backup, executable);
            TryDelete(incoming);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
