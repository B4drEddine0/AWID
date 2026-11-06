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
        // The negative lookbehind excludes sh case-pattern alternation (e.g. "zsh|bash)").
        Assert.DoesNotMatch(@"(?<![A-Za-z_])\|\s*(sh|bash|dash|ash)\b", Code);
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

    // Extracts the lines of a named sh function from Code (comment lines already stripped).
    private static string ExtractShFunction(string name)
    {
        var lines = Code.Split('\n');
        var startIdx = Array.FindIndex(lines, l => Regex.IsMatch(l, $@"^{Regex.Escape(name)}\(\)"));
        if (startIdx < 0) return string.Empty;
        var sb = new System.Text.StringBuilder();
        int depth = 0;
        for (var i = startIdx; i < lines.Length; i++)
        {
            sb.Append(lines[i]).Append('\n');
            foreach (var ch in lines[i]) { if (ch == '{') depth++; else if (ch == '}') depth--; }
            if (i > startIdx && depth == 0) break;
        }
        return sb.ToString();
    }

    [Fact]
    public void Installer_writes_to_shell_specific_config_before_dot_profile()
    {
        // shell_config_files must list zsh-specific and bash-specific files before .profile,
        // so the installer never writes only to .profile (which zsh does not source by default).
        var func = ExtractShFunction("shell_config_files");
        Assert.False(string.IsNullOrEmpty(func), "shell_config_files function not found");

        // For zsh: ~/.zshrc must appear before ~/.profile.
        var zshrcIdx = func.IndexOf(".zshrc", StringComparison.Ordinal);
        var profileAfterZsh = func.IndexOf(".profile", zshrcIdx >= 0 ? zshrcIdx : 0, StringComparison.Ordinal);
        Assert.True(zshrcIdx >= 0, ".zshrc not in shell_config_files");
        Assert.True(profileAfterZsh > zshrcIdx, ".profile must come after .zshrc in zsh branch");

        // For bash on Linux: .bashrc must appear before .profile.
        // The Linux path is under '*)', so find the closing of the Darwin branch first.
        var darwinIdx = func.IndexOf("Darwin)", StringComparison.Ordinal);
        Assert.True(darwinIdx >= 0, "Darwin branch not in shell_config_files bash section");
        var linuxBranchStart = func.IndexOf(";;", darwinIdx, StringComparison.Ordinal);
        Assert.True(linuxBranchStart >= 0, "Linux branch not found after Darwin branch");
        var linuxBranch = func[linuxBranchStart..];
        var bashrcInLinux = linuxBranch.IndexOf(".bashrc", StringComparison.Ordinal);
        var profileInLinux = linuxBranch.IndexOf(".profile", StringComparison.Ordinal);
        Assert.True(bashrcInLinux >= 0, ".bashrc not in Linux bash branch");
        Assert.True(profileInLinux > bashrcInLinux, ".profile must come after .bashrc in Linux bash branch");
    }

    [Fact]
    public void Installer_on_macos_bash_prioritizes_bash_profile_over_bashrc()
    {
        // macOS Terminal opens login shells, which read ~/.bash_profile, not ~/.bashrc.
        // The Darwin branch must list ~/.bash_profile before ~/.bashrc.
        var func = ExtractShFunction("shell_config_files");
        Assert.False(string.IsNullOrEmpty(func), "shell_config_files function not found");

        var darwinIdx = func.IndexOf("Darwin)", StringComparison.Ordinal);
        Assert.True(darwinIdx >= 0, "Darwin branch not in shell_config_files");
        // End of Darwin branch is the first ;; after the Darwin) line.
        var darwinBranchEnd = func.IndexOf(";;", darwinIdx, StringComparison.Ordinal);
        Assert.True(darwinBranchEnd >= 0, "Darwin branch end not found");
        var darwinBranch = func[darwinIdx..darwinBranchEnd];

        var bashProfileIdx = darwinBranch.IndexOf(".bash_profile", StringComparison.Ordinal);
        var bashrcIdx = darwinBranch.IndexOf(".bashrc", StringComparison.Ordinal);
        var profileIdx = darwinBranch.IndexOf(".profile", StringComparison.Ordinal);
        Assert.True(bashProfileIdx >= 0, ".bash_profile not in Darwin branch");
        Assert.True(bashrcIdx >= 0, ".bashrc not in Darwin branch");
        Assert.True(profileIdx >= 0, ".profile not in Darwin branch");
        Assert.True(bashProfileIdx < bashrcIdx, ".bash_profile must come before .bashrc on Darwin");
        Assert.True(bashrcIdx < profileIdx, ".bashrc must come before .profile on Darwin");
    }

    [Fact]
    public void Installer_checks_whether_install_dir_is_already_in_path_before_writing_config()
    {
        // A dir_in_path helper must exist and must be called inside add_to_path.
        Assert.Contains("dir_in_path()", Code);
        Assert.Contains("dir_in_path \"$dir\"", Code);
        // It must split PATH on ':' (IFS=:) to compare components exactly.
        Assert.Contains("IFS=:", Code);
        // add_to_path must call dir_in_path before attempting to write to any config file.
        var addFuncMatch = Regex.Match(Code, @"add_to_path\(\)[^}]+\}", RegexOptions.Singleline);
        Assert.True(addFuncMatch.Success, "add_to_path function not found");
        var addFunc = addFuncMatch.Value;
        var dirCheckAt = addFunc.IndexOf("dir_in_path", StringComparison.Ordinal);
        var writeAt = addFunc.IndexOf("AWID installer", StringComparison.Ordinal);
        Assert.True(dirCheckAt >= 0, "dir_in_path call not found inside add_to_path");
        Assert.True(writeAt >= 0, "AWID installer write not found inside add_to_path");
        Assert.True(dirCheckAt < writeAt, "dir_in_path must be checked before writing config");
    }

    [Fact]
    public void Installer_prints_restart_instructions_after_writing_path_config()
    {
        // After writing the PATH export, the installer must tell the user how to activate it.
        Assert.Contains("new terminal", Code);
        // It must also offer an inline source command.
        Assert.Contains(". %s", Code);
    }

    [Fact]
    public void Installer_upgrade_writes_to_preferred_config_even_when_legacy_profile_has_entry()
    {
        // Root cause of v0.1.3 macOS bug: a previous install (v0.1.2) wrote the AWID PATH entry
        // to ~/.profile (the wrong file for zsh).  On reinstall the old "already written" check
        // looped all config files, found the marker in ~/.profile, and returned early without ever
        // writing to ~/.zshrc.  The fix: only the preferred (first) config file is checked.
        var addFunc = ExtractShFunction("add_to_path");
        Assert.False(string.IsNullOrEmpty(addFunc), "add_to_path function not found");

        // The grep check for the AWID marker must reference the preferred-file variable, not 'f'.
        Assert.Contains("grep -qF \"AWID installer\" \"$_atp_preferred\"", addFunc);

        // The preferred variable must be set to the first element of the config file list.
        Assert.Contains("_atp_preferred", addFunc);
        Assert.Contains("_atp_files", addFunc);

        // The write loop must iterate $_atp_files (the cached list), not re-invoke shell_config_files.
        // We identify the write section by 'added=0', which appears after the preferred-file check.
        var addedZeroIdx = addFunc.IndexOf("added=0", StringComparison.Ordinal);
        Assert.True(addedZeroIdx >= 0, "added=0 sentinel not found in add_to_path");
        var writeLoopIdx = addFunc.IndexOf("for f in $_atp_files", addedZeroIdx, StringComparison.Ordinal);
        Assert.True(writeLoopIdx >= 0, "write loop must iterate $_atp_files");
    }

    [Fact]
    public void Installer_falls_back_to_etc_passwd_when_shell_variable_is_generic()
    {
        // When $SHELL is unset or /bin/sh (e.g. piped through 'curl ... | sh'), the installer must
        // read the user's login shell from /etc/passwd so it still writes to ~/.zshrc on a zsh system.
        var func = ExtractShFunction("shell_config_files");
        Assert.False(string.IsNullOrEmpty(func), "shell_config_files function not found");

        // The fallback reads the 7th colon-delimited field (the login shell) from /etc/passwd.
        Assert.Contains("/etc/passwd", func);
        Assert.Contains("awk -F:", func);
        Assert.Contains("print $7", func);

        // The fallback is only triggered when $SHELL is not a recognised interactive shell.
        // Verify zsh and bash are listed as the recognised cases that bypass the lookup.
        var caseIdx = func.IndexOf("zsh|bash", StringComparison.Ordinal);
        Assert.True(caseIdx >= 0, "recognised-shell fast path (zsh|bash) not found in shell_config_files");
        var passwdIdx = func.IndexOf("/etc/passwd", StringComparison.Ordinal);
        Assert.True(passwdIdx > caseIdx, "/etc/passwd fallback must come after the recognised-shell check");
    }

    private static string RepoFile(string relativePath, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relativePath));
}
