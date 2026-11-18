using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Awid.Tests.Deploy;

/// <summary>
/// deploy-vm/awid-db-backup.sh: run for real under bash with a stub <c>docker</c> that plays pg_dump and pg_restore. They prove the backup is atomic, verified, private and
/// pruned only after a new good one exists. They do NOT prove pg_dump against the real PostgreSQL 18 container or a restore into a fresh database: those are the live
/// procedure in docs/deploy-operations.md (a backup that was never restored is not a backup).
/// </summary>
public sealed class DbBackupScriptTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("awid-backup-test-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private string Backups => Path.Combine(_dir, "backups");
    private string StubLog => Path.Combine(_dir, "docker-calls.log");

    /// <summary>A stub docker: STUB_MODE chooses how pg_dump / pg_restore behave; every call is logged.</summary>
    private string WriteStub()
    {
        var path = Path.Combine(_dir, "docker-stub.sh");
        File.WriteAllText(path, """
            #!/usr/bin/env bash
            echo "$*" >> "${STUB_LOG}"
            # docker exec [-i] <container> <tool> ...
            shift; [ "$1" = "-i" ] && shift; shift
            tool="$1"
            case "${tool}" in
              pg_dump)
                case "${STUB_MODE:-ok}" in
                  dump-fails) echo "pg_dump: error: connection failed" >&2; exit 1 ;;
                  dump-partial) printf 'PGDMP half a dump'; echo "pg_dump: error: connection lost" >&2; exit 1 ;;
                  empty) exit 0 ;;
                  *) printf 'PGDMP fake custom-format dump with a tenant secret DATABASE_URL=postgres://x' ;;
                esac ;;
              pg_restore)
                cat > /dev/null
                case "${STUB_MODE:-ok}" in
                  restore-fails) echo "pg_restore: error: not a valid archive" >&2; exit 1 ;;
                  list-empty) exit 0 ;;
                  *) echo "; Archive created at 2026-11-17"; echo "1; 2615 2200 SCHEMA - public" ;;
                esac ;;
            esac
            """.Replace("\r\n", "\n"));
        return path;
    }

    private (int Exit, string Out, string Err) Run(string mode = "ok", Dictionary<string, string>? env = null)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(RepoFile("deploy-vm/awid-db-backup.sh"));
        start.Environment["AWID_BACKUP_DIR"] = Backups;
        start.Environment["AWID_DOCKER"] = "bash";
        // The stub is invoked as: bash <stub> exec ... : AWID_DOCKER cannot carry an argument, so a tiny wrapper script is used.
        var wrapper = Path.Combine(_dir, "docker");
        File.WriteAllText(wrapper, $"#!/usr/bin/env bash\nexec bash '{WriteStub()}' \"$@\"\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        start.Environment["AWID_DOCKER"] = wrapper;
        start.Environment["STUB_MODE"] = mode;
        start.Environment["STUB_LOG"] = StubLog;
        foreach (var (k, v) in env ?? []) start.Environment[k] = v;

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30_000), "the backup script did not finish");
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    private string[] Dumps() => Directory.Exists(Backups) ? Directory.GetFiles(Backups, "awid_deploy-*.dump").OrderBy(f => f, StringComparer.Ordinal).ToArray() : [];

    private string[] Everything() => Directory.Exists(Backups) ? Directory.GetFileSystemEntries(Backups).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToArray()! : [];

    // ---- behaviour -----------------------------------------------------------------------------------------------------------------

    [LinuxBashFact]
    public void A_backup_is_written_verified_private_and_checksummed()
    {
        var (exit, output, _) = Run();

        Assert.Equal(0, exit);
        var dump = Assert.Single(Dumps());
        Assert.Matches(@"awid_deploy-\d{8}T\d{6}Z\.dump$", dump);
        Assert.Contains("OK:", output);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dump));                          // 0600
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Backups));   // 0700
        Assert.Equal(2, Everything().Length);                                                                              // the dump and its checksum, no temporary files
        var sum = File.ReadAllText(dump + ".sha256");
        Assert.Contains(Path.GetFileName(dump), sum);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dump))), sum[..64]);
        var calls = File.ReadAllText(StubLog);
        Assert.Contains("pg_dump", calls);
        Assert.Contains("pg_restore --list", calls);                                                                       // it was read back
    }

    [LinuxBashFact]
    public void An_existing_directory_that_is_too_open_is_tightened()
    {
        Directory.CreateDirectory(Backups);
        File.SetUnixFileMode(Backups, (UnixFileMode)0b111_111_111);

        Assert.Equal(0, Run().Exit);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Backups));
    }

    [LinuxBashFact]
    public void Only_the_newest_backups_are_kept_and_pruning_follows_a_successful_new_one()
    {
        Directory.CreateDirectory(Backups);
        for (var i = 1; i <= 5; i++)
        {
            var old = Path.Combine(Backups, $"awid_deploy-2026010{i}T000000Z.dump");
            File.WriteAllText(old, "old"); File.WriteAllText(old + ".sha256", "x");
            File.SetLastWriteTimeUtc(old, new DateTime(2026, 1, i, 0, 0, 0, DateTimeKind.Utc));
        }

        var (exit, _, _) = Run(env: new() { ["AWID_BACKUP_KEEP"] = "3" });

        Assert.Equal(0, exit);
        var left = Dumps().Select(Path.GetFileName).ToArray();
        Assert.Equal(3, left.Length);
        Assert.Contains("awid_deploy-20260105T000000Z.dump", left);                                                          // the newest old ones stay ...
        Assert.Contains("awid_deploy-20260104T000000Z.dump", left);
        Assert.DoesNotContain("awid_deploy-20260101T000000Z.dump", left);                                                    // ... the oldest go, with their checksums
        Assert.False(File.Exists(Path.Combine(Backups, "awid_deploy-20260101T000000Z.dump.sha256")));
    }

    [LinuxBashFact]
    public void A_failed_dump_leaves_no_partial_backup_and_never_prunes_the_old_ones()
    {
        Directory.CreateDirectory(Backups);
        for (var i = 1; i <= 4; i++) File.WriteAllText(Path.Combine(Backups, $"awid_deploy-2026010{i}T000000Z.dump"), "old");

        var (exit, _, err) = Run("dump-fails", new() { ["AWID_BACKUP_KEEP"] = "2" });

        Assert.Equal(1, exit);
        Assert.Contains("FAILED", err);
        Assert.Equal(4, Everything().Length);                                                                               // exactly the four old ones: nothing new, nothing removed
    }

    [LinuxBashFact]
    public void A_dump_that_failed_half_way_is_never_kept_even_though_it_has_content()
    {
        // pg_dump died after writing some bytes: the file is not empty, and the (stubbed) listing would accept it. Only the exit status tells it is incomplete.
        var (exit, _, err) = Run("dump-partial");

        Assert.Equal(1, exit);
        Assert.Contains("pg_dump failed", err);
        Assert.Empty(Everything());
    }

    [LinuxBashFact]
    public void An_empty_dump_is_a_failure()
    {
        var (exit, _, err) = Run("empty");
        Assert.Equal(1, exit);
        Assert.Contains("empty", err);
        Assert.Empty(Everything());
    }

    [LinuxBashFact]
    public void A_dump_that_pg_restore_cannot_read_is_a_failure_and_is_not_kept()
    {
        var (exit, _, err) = Run("restore-fails");
        Assert.Equal(1, exit);
        Assert.Contains("cannot be read back", err);
        Assert.Empty(Everything());
    }

    [LinuxBashFact]
    public void A_listing_that_prints_nothing_is_a_failure()
    {
        var (exit, _, _) = Run("list-empty");
        Assert.Equal(1, exit);
        Assert.Empty(Everything());
    }

    [LinuxBashFact]
    public void A_failed_run_never_prints_the_dump_contents()
    {
        var (_, output, err) = Run("restore-fails");
        Assert.DoesNotContain("DATABASE_URL", output + err);
    }

    [LinuxBashFact]
    public void The_retention_must_be_a_positive_whole_number_and_names_a_safe_alphabet()
    {
        foreach (var keep in new[] { "0", "abc", "-1", "1.5", "" })
        {
            var (exit, _, err) = Run(env: new() { ["AWID_BACKUP_KEEP"] = keep });
            if (keep == "") { Assert.Equal(0, exit); continue; }   // empty means "use the default" (the :- form)
            Assert.Equal(1, exit);
            Assert.Contains("AWID_BACKUP_KEEP", err);
        }
        var (e2, _, err2) = Run(env: new() { ["AWID_PG_CONTAINER"] = "pg; rm -rf /" });
        Assert.Equal(1, e2);
        Assert.Contains("letters, digits", err2);
    }

    [LinuxBashFact]
    public void Nothing_reaches_docker_when_the_settings_are_refused()
    {
        Run(env: new() { ["AWID_BACKUP_KEEP"] = "0" });
        Assert.False(File.Exists(StubLog));
    }

    // ---- static ---------------------------------------------------------------------------------------------------------------------

    private static string Code() => string.Join('\n', File.ReadAllLines(RepoFile("deploy-vm/awid-db-backup.sh")).Where(l => !l.TrimStart().StartsWith('#')));

    [Fact]
    public void The_script_touches_only_its_directory_and_never_the_network_or_a_password()
    {
        var code = Code();
        Assert.DoesNotMatch(@"\brm\s+-[a-zA-Z]*r", code);
        Assert.DoesNotMatch(@"\b(curl|wget|scp|rsync|ssh|nc|az)\s", code);
        Assert.DoesNotMatch(@"(?i)PGPASSWORD|--password", code);
        Assert.DoesNotMatch(@"\b(DROP|DELETE|TRUNCATE|ALTER)\b", code);
        Assert.Contains("--format=custom", code);
        Assert.Contains("umask 077", Code());
    }

    [Fact]
    public void The_script_has_unix_line_endings()
    {
        Assert.DoesNotContain('\r', File.ReadAllText(RepoFile("deploy-vm/awid-db-backup.sh")));
        Assert.Matches(@"(?m)^\*\.sh\s+text eol=lf", File.ReadAllText(RepoFile(".gitattributes")));
    }

    [Fact]
    public void The_units_run_the_script_as_a_one_shot_alert_on_failure_and_catch_up_after_downtime()
    {
        var service = File.ReadAllText(RepoFile("deploy-vm/awid-db-backup.service"));
        var failed = File.ReadAllText(RepoFile("deploy-vm/awid-db-backup-failed.service"));
        var timer = File.ReadAllText(RepoFile("deploy-vm/awid-db-backup.timer"));

        Assert.Contains("Type=oneshot", service);
        Assert.Contains("ExecStart=/usr/local/sbin/awid-db-backup.sh", service);
        Assert.Contains("OnFailure=awid-db-backup-failed.service", service);
        Assert.Contains("NoNewPrivileges=true", service);
        Assert.Contains("-p crit", failed);
        Assert.Contains("awid-db-backup-ALERT", failed);
        Assert.Contains("Persistent=true", timer);
        Assert.Matches(@"OnCalendar=\*-\*-\* \d\d:\d\d:\d\d", timer);
        Assert.Matches(@"(?m)^\s*Requires=docker\.service", service);
    }
}
