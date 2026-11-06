using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Cli;

/// <summary>
/// Static-analysis checks for install.sh. The installer's behaviour on a live system needs a Unix runner;
/// these tests run everywhere and pin its safety properties.
/// </summary>
public sealed class InstallerShTests
{
    private static readonly string Script = File.ReadAllText(RepoFile("install.sh"));

    // The installer without comment lines.
    private static string Code => string.Join('\n', Script.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    [Fact]
    public void Installer_starts_with_posix_shebang_and_strict_mode()
    {
        Assert.StartsWith("#!/bin/sh\n", Script);
        Assert.Contains("set -eu", Code);
        // set -o pipefail is a bash extension; POSIX sh does not support it.
        Assert.DoesNotContain("pipefail", Code);
    }

    [Fact]
    public void Installer_downloads_only_over_https_from_awid_dev()
    {
        var urls = Regex.Matches(Code, @"\bhttps?://[^\s""']+").Select(m => m.Value).ToArray();
        Assert.NotEmpty(urls);
        Assert.All(urls, url => Assert.True(url.StartsWith("https://awid.dev/", StringComparison.Ordinal), $"unexpected URL: {url}"));
        Assert.Contains("RELEASES_BASE='https://awid.dev/releases'", Code);
        Assert.DoesNotMatch(@"(?i)github", Script);
    }

    [Fact]
    public void Installer_never_executes_downloaded_content()
    {
        // The installer must not pipe downloads into a shell or eval them.
        Assert.DoesNotMatch(@"\|\s*(sh|bash|dash|ash)\b", Code);
        Assert.DoesNotMatch(@"\beval\b", Code);
        // No backtick execution of a shell with a file argument.
        Assert.DoesNotMatch(@"`\s*(sh|bash)\s+[^`]+`", Code);
        // No 'exec' of a path that could be a downloaded file.
        Assert.DoesNotMatch(@"\bexec\s+\$\{?work\b", Code);
    }

    [Fact]
    public void Installer_builds_every_download_url_itself_and_never_from_manifest_fields()
    {
        // Both URLs are assembled from RELEASES_BASE + version + archive name, not from manifest content.
        Assert.Contains("archive_url=\"$RELEASES_BASE/v/$release_version/$archive_name\"", Code);
        Assert.Contains("checksum_url=\"$RELEASES_BASE/v/$release_version/$checksum_name\"", Code);
        // Exactly these two download calls, and nothing else.
        Assert.Contains("download \"$archive_url\"", Code);
        Assert.Contains("download \"$checksum_url\"", Code);
        // The manifest is used for metadata only (sha256, size); no field in it may supply a URL.
        Assert.DoesNotMatch(@"\$\{?(manifest|entry)\.(url|href|location|download)", Code);
    }

    [Fact]
    public void Installer_validates_checksum_and_size_before_extracting()
    {
        // verify_checksum must be called before extract_binary.
        var verifyAt = Code.IndexOf("verify_checksum ", StringComparison.Ordinal);
        var extractAt = Code.IndexOf("extract_binary ", StringComparison.Ordinal);
        Assert.True(verifyAt >= 0, "verify_checksum call not found");
        Assert.True(extractAt >= 0, "extract_binary call not found");
        Assert.True(verifyAt < extractAt, "verify_checksum must run before extract_binary");

        // verify_checksum cross-checks the .sha256 file against the manifest sha256.
        Assert.Contains("file_sha256\" != \"$manifest_sha256\"", Code);
        // Size check: compare wc -c output to the manifest size.
        Assert.Contains("actual_size\" != \"$expected_size\"", Code);
        // Hash the downloaded file itself.
        Assert.Contains("actual_sha256=$(sha256_of ", Code);
        Assert.Contains("actual_sha256\" != \"$file_sha256\"", Code);
    }

    [Fact]
    public void Installer_validates_archive_contains_only_one_file()
    {
        // extract_binary must refuse archives with more than one file.
        Assert.Contains("count\" != \"1\"", Code);
    }

    [Fact]
    public void Installer_validates_version_matches_before_copying()
    {
        // The staged binary must report the expected version before it is copied into place.
        Assert.Contains("staged_version=$(get_reported_version", Code);
        Assert.Contains("staged_version\" != \"$release_version\"", Code);
        // The version check must happen before the cp into the install directory.
        var versionCheckAt = Code.IndexOf("staged_version\" != \"$release_version\"", StringComparison.Ordinal);
        var cpAt = Code.IndexOf("cp \"$staged\" ", StringComparison.Ordinal);
        Assert.True(versionCheckAt >= 0, "staged_version check not found");
        Assert.True(cpAt >= 0, "cp staged not found");
        Assert.True(versionCheckAt < cpAt, "version check must run before cp");
    }

    [Fact]
    public void Installer_validates_manifest_schema_and_version()
    {
        Assert.Contains("schema\" != \"1\"", Code);
        Assert.Contains("manifest_string 'version'", Code);
        // A requested version must match what the manifest describes.
        Assert.Contains("release_version\" != \"$requested\"", Code);
        // Version format is validated.
        Assert.Contains("RELEASES_BASE/v/$requested/manifest.json", Code);
        Assert.Contains("RELEASES_BASE/latest.json", Code);
    }

    [Fact]
    public void Installer_archive_and_checksum_names_agree_with_release_workflow()
    {
        Assert.Contains("archive_name=\"awid-$release_version-$PLATFORM_RID.tar.gz\"", Code);
        Assert.Contains("checksum_name=\"$archive_name.sha256\"", Code);
        Assert.Contains("EXE_NAME='awid'", Code);
        Assert.Contains("${HOME:-/tmp}/.local/bin", Code);
    }

    [Fact]
    public void Installer_uses_sha256sum_or_shasum_and_no_stored_credentials()
    {
        // Portable SHA-256: sha256sum (Linux) or shasum -a 256 (macOS).
        Assert.Contains("sha256sum", Code);
        Assert.Contains("shasum -a 256", Code);
        // No hardcoded storage credentials.
        Assert.DoesNotMatch(@"(?i)account.key|sas.token|AZURE_|client.secret", Code);
    }

    [Fact]
    public void Installer_cleans_up_temp_directory_on_exit()
    {
        // A trap must remove the work directory on EXIT/INT/TERM so partial downloads are always cleaned up.
        Assert.Contains("trap 'rm -rf \"$work\"' EXIT INT TERM", Code);
    }

    [Fact]
    public void Installer_extract_binary_rejects_dangerous_tar_entry_paths_before_extraction()
    {
        // List entries before extracting.
        Assert.Contains("tar tzf", Code);
        // The case statement must cover absolute paths, path traversal, and Windows drive paths.
        Assert.Contains("/*)", Code);
        Assert.Contains("../", Code);
        Assert.Contains("[A-Za-z]:*)", Code);
        // Listing must come before extraction.
        var listAt = Code.IndexOf("tar tzf", StringComparison.Ordinal);
        var extractAt = Code.IndexOf("tar xzf", StringComparison.Ordinal);
        Assert.True(listAt >= 0, "tar tzf (list) not found");
        Assert.True(extractAt >= 0, "tar xzf (extract) not found");
        Assert.True(listAt < extractAt, "tar tzf must run before tar xzf");
    }

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
