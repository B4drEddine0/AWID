using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Awid.Tests.Deploy;

/// <summary>Runs only on Linux with bash, gpg, curl and openssl (the script's tools); the Linux CI job has them.</summary>
public sealed class BackupToolsFactAttribute : FactAttribute
{
    public BackupToolsFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || BashFactAttribute.BashPath is null) { Skip = "needs Linux and bash; the Linux CI job runs this check."; return; }
        foreach (var tool in new[] { "gpg", "curl", "openssl", "base64", "sha256sum" })
        {
            if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(d => d.Length > 0 && File.Exists(Path.Combine(d, tool)))) { Skip = $"needs {tool} on PATH."; return; }
        }
    }
}

/// <summary>A throw-away OpenPGP key pair: the private half stays in <see cref="PrivateHome"/> (the "owner's machine"), the public half is the only thing in <see cref="PublicHome"/> (the "VM").</summary>
public sealed class GpgFixture : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("awid-gpg-").FullName;
    public string PrivateHome { get; }
    public string PublicHome { get; }
    public string Fingerprint { get; } = "";

    public GpgFixture()
    {
        PrivateHome = Path.Combine(_root, "priv");
        PublicHome = Path.Combine(_root, "pub");
        if (!OperatingSystem.IsLinux() || !new BackupToolsFactAttribute().Skip.IsNullOrEmpty()) return;   // nothing to do where the tests are skipped
        foreach (var home in new[] { PrivateHome, PublicHome }) { Directory.CreateDirectory(home); File.SetUnixFileMode(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

        Gpg(PrivateHome, "--batch", "--pinentry-mode", "loopback", "--passphrase", "", "--quick-generate-key", "AWID backup test <backup-test@example.invalid>", "ed25519", "cert", "never");
        var listing = Gpg(PrivateHome, "--batch", "--list-keys", "--with-colons");
        Fingerprint = Regex.Match(listing, @"(?m)^fpr:::::::::([0-9A-F]{40}):").Groups[1].Value;
        Gpg(PrivateHome, "--batch", "--pinentry-mode", "loopback", "--passphrase", "", "--quick-add-key", Fingerprint, "cv25519", "encr", "never");
        var publicKey = Path.Combine(_root, "public.pgp");
        Gpg(PrivateHome, "--batch", "--yes", "--output", publicKey, "--export", Fingerprint);
        Gpg(PublicHome, "--batch", "--import", publicKey);
    }

    public static string Gpg(string home, params string[] args)
    {
        var start = new ProcessStartInfo("gpg") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("--homedir"); start.ArgumentList.Add(home);
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000), "gpg did not finish");
        Assert.True(p.ExitCode == 0, $"gpg {string.Join(' ', args.Take(3))} failed: {e.Result}");
        return o.Result;
    }

    /// <summary>What the OWNER can do and the VM cannot: decrypt.</summary>
    public byte[] Decrypt(string file)
    {
        var start = new ProcessStartInfo("gpg") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "--homedir", PrivateHome, "--batch", "--pinentry-mode", "loopback", "--passphrase", "", "--decrypt", file }) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        using var ms = new MemoryStream();
        var copy = p.StandardOutput.BaseStream.CopyToAsync(ms);
        var err = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000));
        copy.GetAwaiter().GetResult();
        Assert.True(p.ExitCode == 0, "decryption failed: " + err.Result);
        return ms.ToArray();
    }

    public void Dispose()
    {
        try
        {
            foreach (var home in new[] { PrivateHome, PublicHome })
                if (Directory.Exists(home)) using (Process.Start(new ProcessStartInfo("gpgconf", ["--homedir", home, "--kill", "all"]) { UseShellExecute = false, RedirectStandardError = true })) { }
            Directory.Delete(_root, true);
        }
        catch (Exception) { /* a temp folder */ }
    }
}

internal static class StringNullExtensions { public static bool IsNullOrEmpty(this string? s) => string.IsNullOrEmpty(s); }

/// <summary>A fake of the two Azure endpoints the script talks to: the instance metadata token endpoint and Blob Storage's Put Blob, with the rules the real service applies.</summary>
public sealed class FakeAzure : IAsyncDisposable
{
    public const string Token = "fake-imds-token-0123456789abcdef-SECRET";
    private readonly WebApplication _app;
    private readonly Dictionary<string, byte[]> _blobs = new();
    private readonly object _lock = new();

    public sealed record Put(string Path, Dictionary<string, string> Headers, byte[] Body, int Status, string? Error);

    public List<Put> Puts { get; } = [];
    public int ImdsCalls { get; private set; }
    public int ImdsStatus { get; set; } = 200;
    public string Address { get; }

    /// <summary>Overrides the answer to the n-th (1-based) PUT: (status, x-ms-error-code), or null for the service's own rules.</summary>
    public Func<int, (int Status, string? Error)?> Force { get; set; } = _ => null;

    public Dictionary<string, byte[]> Blobs { get { lock (_lock) return new(_blobs); } }
    public List<Put> Snapshot() { lock (_lock) return [.. Puts]; }

    private FakeAzure(WebApplication app, string address) { _app = app; Address = address; }

    public static async Task<FakeAzure> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeAzure? self = null;

        app.MapGet("/metadata/identity/oauth2/token", (HttpContext c) =>
        {
            lock (self!._lock) self.ImdsCalls++;
            if (c.Request.Headers["Metadata"] != "true" || c.Request.Query["resource"] != "https://storage.azure.com/") return Results.StatusCode(400);
            if (self!.ImdsStatus != 200) return Results.StatusCode(self.ImdsStatus);
            return Results.Text($"{{\"access_token\":\"{Token}\",\"client_id\":\"00000000-0000-0000-0000-000000000000\",\"expires_in\":\"86399\",\"resource\":\"https://storage.azure.com/\",\"token_type\":\"Bearer\"}}", "application/json");
        });

        app.MapPut("/{container}/{**blob}", async (HttpContext c, string container, string blob) =>
        {
            using var ms = new MemoryStream();
            await c.Request.Body.CopyToAsync(ms);
            var body = ms.ToArray();
            var headers = c.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
            var path = $"{container}/{blob}";
            int index;
            (int Status, string? Error) result;
            lock (self!._lock)
            {
                index = self.Puts.Count + 1;
                var forced = self.Force(index);
                if (forced is { } f) result = f;
                else if (headers.GetValueOrDefault("Authorization") != $"Bearer {Token}") result = (401, "AuthenticationFailed");
                else if (headers.GetValueOrDefault("x-ms-blob-type") != "BlockBlob" || !headers.ContainsKey("x-ms-version")) result = (400, "MissingRequiredHeader");
                else if (headers.GetValueOrDefault("If-None-Match") != "*") result = (400, "InvalidHeaderValue");
                else if (headers.GetValueOrDefault("Content-MD5") != Convert.ToBase64String(MD5.HashData(body))) result = (400, "Md5Mismatch");
                else if (self._blobs.ContainsKey(path)) result = (403, "UnauthorizedBlobOverwrite");   // what the AWID Backup Uploader role (create only) gets for an existing name
                else { self._blobs[path] = body; result = (201, null); }
                self.Puts.Add(new Put(path, headers, body, result.Status, result.Error));
            }
            if (result.Error is not null) c.Response.Headers["x-ms-error-code"] = result.Error;
            return Results.StatusCode(result.Status);
        });

        await app.StartAsync();
        self = new FakeAzure(app, app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First().TrimEnd('/'));
        return self;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

/// <summary>
/// deploy-vm/awid-db-backup.sh run for real under bash with REAL gpg and curl, a stub <c>docker</c> that plays pg_dump and pg_restore, and <see cref="FakeAzure"/>. They prove: the dump is read
/// back, encrypted to the public key (and decrypts with the private one), never left in the clear, checksummed, kept 14 locally; the upload carries a Content-MD5 and If-None-Match, uses unique
/// names, treats 403 UnauthorizedBlobOverwrite as "exists" without retrying, retries transient failures only with NEW names, and nothing it prints ever contains the token. They do NOT prove the
/// real PostgreSQL 18 pg_dump, the real instance metadata service, the real Azure authorization of the role (tested by hand on 2026-11-25) or a restore on the VM: those are the live procedure.
/// </summary>
public sealed class DbBackupScriptTests(GpgFixture gpg) : IClassFixture<GpgFixture>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("awid-backup-test-").FullName;
    private const string DumpBytes = "PGDMP fake custom-format dump with a tenant secret DATABASE_URL=postgres://x";

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string RepoFile(string relative, [CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", relative));

    private string Backups => Path.Combine(_dir, "backups");
    private string StubLog => Path.Combine(_dir, "docker-calls.log");

    private string WriteDockerStub()
    {
        var stub = Path.Combine(_dir, "docker-stub.sh");
        File.WriteAllText(stub, """
            #!/usr/bin/env bash
            echo "$*" >> "${STUB_LOG}"
            shift; [ "$1" = "-i" ] && shift; shift
            case "$1" in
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
        var wrapper = Path.Combine(_dir, "docker");
        File.WriteAllText(wrapper, $"#!/usr/bin/env bash\nexec bash '{stub}' \"$@\"\n");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return wrapper;
    }

    /// <summary>A gpg that behaves like the real one except for encryption: it fails, or writes something that is not encrypted at all.</summary>
    private string WriteGpgWrapper(string encryptMode)
    {
        var wrapper = Path.Combine(_dir, "gpg-wrapper.sh");
        File.WriteAllText(wrapper, $$"""
            #!/usr/bin/env bash
            out=""; enc=0; prev=""
            for a in "$@"; do [ "$prev" = "--output" ] && out="$a"; [ "$a" = "--encrypt" ] && enc=1; prev="$a"; done
            if [ "$enc" = 1 ]; then
              case "{{encryptMode}}" in
                fail) echo "gpg: encryption failed: Unusable public key" >&2; exit 2 ;;
                plain) printf 'this is NOT an OpenPGP message: DATABASE_URL=postgres://x' > "$out"; exit 0 ;;
              esac
            fi
            exec gpg "$@"
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return wrapper;
    }

    private Dictionary<string, string> Env(FakeAzure? azure, string mode = "ok") => new()
    {
        ["AWID_BACKUP_DIR"] = Backups,
        ["AWID_DOCKER"] = WriteDockerStub(),
        ["STUB_MODE"] = mode,
        ["STUB_LOG"] = StubLog,
        ["AWID_BACKUP_GPG_HOMEDIR"] = gpg.PublicHome,
        ["AWID_BACKUP_GPG_RECIPIENT"] = gpg.Fingerprint,
        ["AWID_BACKUP_UPLOAD"] = azure is null ? "off" : "on",
        ["AWID_BACKUP_STORAGE_ACCOUNT"] = "awidbackupexample",
        ["AWID_BLOB_ENDPOINT"] = azure?.Address ?? "",
        ["AWID_IMDS_ENDPOINT"] = azure?.Address ?? "http://169.254.169.254",
        ["AWID_BACKUP_RETRY_DELAY"] = "0",
    };

    private (int Exit, string Out, string Err) Run(Dictionary<string, string> env)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(RepoFile("deploy-vm/awid-db-backup.sh"));
        foreach (var (k, v) in env) if (v.Length > 0 || k == "AWID_BACKUP_BLOB_PREFIX") start.Environment[k] = v;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), "the backup script did not finish");
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    private string[] Encrypted() => Directory.Exists(Backups) ? Directory.GetFiles(Backups, "awid_deploy-*.dump.gpg").OrderBy(f => f, StringComparer.Ordinal).ToArray() : [];
    private string[] Everything() => Directory.Exists(Backups) ? Directory.GetFileSystemEntries(Backups).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToArray()! : [];

    private void AssertNoPlaintextAnywhere()
    {
        foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("docker-calls.log") && !f.Contains("docker-stub") && !f.Contains("gpg-wrapper") && !f.EndsWith("/docker")))
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain("PGDMP", text);
            Assert.DoesNotContain("DATABASE_URL", text);
        }
        Assert.DoesNotContain(Everything(), n => n.StartsWith(".work", StringComparison.Ordinal));   // the work directory is gone
    }

    // ---- success ---------------------------------------------------------------------------------------------------------------------

    [BackupToolsFact]
    public async Task A_backup_is_read_back_encrypted_to_the_public_key_checksummed_private_and_uploaded_with_its_integrity_headers()
    {
        await using var azure = await FakeAzure.StartAsync();

        var (exit, output, err) = Run(Env(azure));

        Assert.True(exit == 0, err);
        var file = Assert.Single(Encrypted());
        Assert.Matches(@"awid_deploy-\d{8}T\d{6}Z-[0-9a-f]{8}\.dump\.gpg$", file);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));                          // 0600
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Backups));   // 0700
        Assert.Equal(3, Everything().Length);                                                                              // the encrypted dump, its checksum and its uploaded marker: nothing else
        var sum = File.ReadAllText(file + ".sha256");
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))), sum[..64]);
        Assert.Contains("pg_restore --list", File.ReadAllText(StubLog));                                                   // read back before it was encrypted
        AssertNoPlaintextAnywhere();

        // The OWNER, holding the private key, gets the original dump back; the VM's home has no secret key at all.
        Assert.Equal(DumpBytes, Encoding.UTF8.GetString(gpg.Decrypt(file)));
        Assert.DoesNotContain("sec", GpgFixture.Gpg(gpg.PublicHome, "--batch", "--list-secret-keys", "--with-colons").Split('\n').Select(l => l.Split(':')[0]));

        // The upload: one Put Blob with the headers the service needs and the bytes of the local file.
        var put = Assert.Single(azure.Snapshot());
        Assert.Equal(201, put.Status);
        Assert.Matches(@"^deploy-db/dumps/awid_deploy-\d{8}T\d{6}Z-[0-9a-f]{8}\.dump\.gpg$", put.Path);
        Assert.Equal(File.ReadAllBytes(file), put.Body);
        Assert.Equal(Convert.ToBase64String(MD5.HashData(put.Body)), put.Headers["Content-MD5"]);
        Assert.Equal("*", put.Headers["If-None-Match"]);
        Assert.Equal("BlockBlob", put.Headers["x-ms-blob-type"]);
        Assert.Equal(1, azure.ImdsCalls);
        Assert.Equal(put.Path["deploy-db/".Length..], File.ReadAllText(file + ".uploaded").Trim());
        Assert.Contains("OK: uploaded awidbackupexample/deploy-db/dumps/", output);
        Assert.DoesNotContain(FakeAzure.Token, output + err);                                                              // the token is never printed
        Assert.DoesNotContain("DATABASE_URL", output + err);
    }

    [BackupToolsFact]
    public async Task A_backup_succeeds_when_the_default_home_directory_is_unusable_as_under_the_service_sandbox()
    {
        // The unit sets ProtectHome=true, so root's home is unusable. A gpg call without --homedir then fails with "can't create
        // directory ~/.gnupg" and prints nothing, which the 2026-11-25 production run mistook for "output is not encrypted".
        await using var azure = await FakeAzure.StartAsync();
        var env = Env(azure);
        env["HOME"] = "/dev/null/no-home";   // a path below a file: unusable even for root

        var (exit, _, err) = Run(env);

        Assert.True(exit == 0, err);
        Assert.Single(Encrypted());
        Assert.Single(azure.Snapshot());
        AssertNoPlaintextAnywhere();
    }

    // ---- the key ring (AWID_BACKUP_KIND=keyring) ---------------------------------------------------------------------------------------

    private const string RingSecret = "<key id=\"k1\"><masterKey>KEYRING-MATERIAL-DO-NOT-LEAK</masterKey></key>";
    private string Ring => Path.Combine(_dir, "ring");

    private string WriteRing(string fileName = "key-0a1b2c3d-1111-2222-3333-444455556666.xml")
    {
        Directory.CreateDirectory(Ring);
        File.WriteAllText(Path.Combine(Ring, fileName), RingSecret);
        return Ring;
    }

    private Dictionary<string, string> RingEnv(FakeAzure? azure, string? ring = null)
    {
        var env = Env(azure);
        env["AWID_BACKUP_KIND"] = "keyring";
        env["AWID_KEYRING_DIR"] = ring ?? Ring;
        env["HOME"] = "/dev/null/no-home";   // the unit's ProtectHome=true: the default gpg home is unusable
        return env;
    }

    private static string Tool(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000));
        Assert.True(p.ExitCode == 0, $"{file} failed: {e.Result}");
        return o.Result;
    }

    [BackupToolsFact]
    public async Task A_key_ring_backup_is_a_tar_encrypted_to_the_public_key_uploaded_under_its_own_prefix_and_restores_the_exact_key_files()
    {
        await using var azure = await FakeAzure.StartAsync();
        WriteRing();
        File.WriteAllText(Path.Combine(Ring, "key-ffffffff-0000-0000-0000-000000000000.xml"), RingSecret + "-second");

        var (exit, output, err) = Run(RingEnv(azure));

        Assert.True(exit == 0, err);
        var file = Assert.Single(Directory.GetFiles(Backups, "awid_keyring-*.tar.gpg"));
        Assert.Matches(@"awid_keyring-\d{8}T\d{6}Z-[0-9a-f]{8}\.tar\.gpg$", file);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Equal(3, Everything().Length);                                                                              // the encrypted archive, its checksum and its uploaded marker
        Assert.False(File.Exists(StubLog));                                                                                // the key ring never touches Docker or the database
        Assert.Contains("OK: uploaded awidbackupexample/deploy-db/keyring/awid_keyring-", output);

        // The OWNER decrypts and restores exactly the key files; the VM's home holds no secret key.
        var tar = Path.Combine(_dir, "ring-restored.tar");
        File.WriteAllBytes(tar, gpg.Decrypt(file));
        var restored = Path.Combine(_dir, "ring-restored");
        Directory.CreateDirectory(restored);
        Tool("tar", "-xf", tar, "-C", restored);
        Assert.Equal(RingSecret, File.ReadAllText(Path.Combine(restored, "key-0a1b2c3d-1111-2222-3333-444455556666.xml")));
        Assert.Equal(RingSecret + "-second", File.ReadAllText(Path.Combine(restored, "key-ffffffff-0000-0000-0000-000000000000.xml")));

        // Nothing readable outside the encrypted file: neither on the VM side nor in anything the script printed.
        foreach (var f in Directory.EnumerateFiles(Backups, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("KEYRING-MATERIAL", Encoding.Latin1.GetString(File.ReadAllBytes(f)));
        Assert.DoesNotContain("KEYRING-MATERIAL", output + err);
        Assert.DoesNotContain(Everything(), n => n.StartsWith(".work", StringComparison.Ordinal));

        var put = Assert.Single(azure.Snapshot());
        Assert.Equal(201, put.Status);
        Assert.Matches(@"^deploy-db/keyring/awid_keyring-\d{8}T\d{6}Z-[0-9a-f]{8}\.tar\.gpg$", put.Path);
        Assert.Equal(File.ReadAllBytes(file), put.Body);
        Assert.Equal(Convert.ToBase64String(MD5.HashData(put.Body)), put.Headers["Content-MD5"]);
        Assert.Equal("*", put.Headers["If-None-Match"]);
        Assert.DoesNotContain(FakeAzure.Token, output + err);
    }

    [BackupToolsFact]
    public async Task A_key_ring_backup_refuses_a_missing_directory_or_one_without_a_key_file_and_uploads_nothing()
    {
        await using var azure = await FakeAzure.StartAsync();

        var (missingExit, _, missingErr) = Run(RingEnv(azure, Path.Combine(_dir, "no-such-ring")));
        Assert.Equal(1, missingExit);
        Assert.Contains("does not exist", missingErr);

        Directory.CreateDirectory(Ring);
        File.WriteAllText(Path.Combine(Ring, "README.txt"), "not a key");
        var (emptyExit, _, emptyErr) = Run(RingEnv(azure));
        Assert.Equal(1, emptyExit);
        Assert.Contains("no key-*.xml file", emptyErr);

        Assert.Empty(azure.Snapshot());
        Assert.Empty(Directory.GetFiles(Backups, "*.gpg"));
        Assert.DoesNotContain(Everything(), n => n.StartsWith(".work", StringComparison.Ordinal));
    }

    [BackupToolsFact]
    public async Task A_key_ring_backup_refuses_a_backup_directory_inside_the_key_ring_and_an_unknown_kind()
    {
        await using var azure = await FakeAzure.StartAsync();
        WriteRing();

        var inside = RingEnv(azure);
        inside["AWID_BACKUP_DIR"] = Path.Combine(Ring, "backups");
        var (insideExit, _, insideErr) = Run(inside);
        Assert.Equal(1, insideExit);
        Assert.Contains("inside the key ring", insideErr);

        var unknown = Env(azure);
        unknown["AWID_BACKUP_KIND"] = "everything";
        var (unknownExit, _, unknownErr) = Run(unknown);
        Assert.Equal(1, unknownExit);
        Assert.Contains("must be db or keyring", unknownErr);
        Assert.Empty(azure.Snapshot());
    }

    [BackupToolsFact]
    public async Task Database_and_key_ring_backups_in_one_directory_prune_only_their_own_files()
    {
        await using var azure = await FakeAzure.StartAsync();
        WriteRing();
        var db = Env(azure); db["AWID_BACKUP_KEEP"] = "1";
        var ring = RingEnv(azure); ring["AWID_BACKUP_KEEP"] = "1";

        Assert.Equal(0, Run(db).Exit);
        Assert.Equal(0, Run(db).Exit);
        Assert.Equal(0, Run(ring).Exit);
        Assert.Equal(0, Run(ring).Exit);

        Assert.Single(Directory.GetFiles(Backups, "awid_deploy-*.dump.gpg"));
        Assert.Single(Directory.GetFiles(Backups, "awid_keyring-*.tar.gpg"));
        Assert.Equal(4, azure.Blobs.Count);                                                                                // pruning is local only: every upload stays in the container
    }

    [BackupToolsFact]
    public async Task A_key_ring_backup_that_hits_an_existing_blob_name_is_kept_locally_and_not_retried()
    {
        await using var azure = await FakeAzure.StartAsync();
        WriteRing();
        azure.Force = n => n == 1 ? (403, "UnauthorizedBlobOverwrite") : null;

        var (exit, _, err) = Run(RingEnv(azure));

        Assert.Equal(3, exit);
        Assert.Contains("already exists", err);
        Assert.Single(azure.Snapshot());
        Assert.Single(Directory.GetFiles(Backups, "awid_keyring-*.tar.gpg"));
    }

    [BackupToolsFact]
    public async Task Every_run_gets_its_own_unique_name_locally_and_in_the_blob_container()
    {
        await using var azure = await FakeAzure.StartAsync();

        Assert.Equal(0, Run(Env(azure)).Exit);
        Assert.Equal(0, Run(Env(azure)).Exit);                                                                             // the same second is possible: the random part still differs

        Assert.Equal(2, Encrypted().Length);
        Assert.Equal(2, azure.Blobs.Count);
        Assert.Equal(2, azure.Snapshot().Select(p => p.Path).Distinct().Count());
        Assert.All(azure.Snapshot(), p => Assert.Equal(201, p.Status));
    }

    [BackupToolsFact]
    public void With_the_upload_switched_off_explicitly_the_backup_stays_local_and_says_so()
    {
        var (exit, _, err) = Run(Env(null));

        Assert.Equal(0, exit);
        Assert.Single(Encrypted());
        Assert.Contains("nothing was uploaded", err);
        Assert.False(File.Exists(Encrypted()[0] + ".uploaded"));
    }

    // ---- upload failures --------------------------------------------------------------------------------------------------------------

    [BackupToolsFact]
    public async Task A_403_UnauthorizedBlobOverwrite_is_a_name_that_exists_it_is_not_retried_and_the_local_backup_is_kept()
    {
        await using var azure = await FakeAzure.StartAsync();
        azure.Force = _ => (403, "UnauthorizedBlobOverwrite");

        var (exit, _, err) = Run(Env(azure));

        Assert.Equal(3, exit);                                                                                             // local copy exists, upload failed
        Assert.Contains("already exists", err);
        Assert.Contains("UnauthorizedBlobOverwrite", err);
        Assert.Contains("not retried", err);
        Assert.Single(azure.Snapshot());                                                                                   // one attempt: never again with that name, never with another
        var file = Assert.Single(Encrypted());
        Assert.False(File.Exists(file + ".uploaded"));
        Assert.DoesNotContain(FakeAzure.Token, err);
        AssertNoPlaintextAnywhere();
    }

    [BackupToolsFact]
    public async Task A_name_that_really_exists_in_the_container_is_refused_by_the_service_and_the_script_reports_it()
    {
        await using var azure = await FakeAzure.StartAsync();
        Assert.Equal(0, Run(Env(azure)).Exit);
        var first = Encrypted().Single();
        // Plant the NEXT run's name by making the fake think every name exists: the second run must fail loudly, not overwrite.
        azure.Force = _ => (403, "UnauthorizedBlobOverwrite");

        var (exit, _, err) = Run(Env(azure));

        Assert.Equal(3, exit);
        Assert.Contains("already exists", err);
        Assert.Equal(2, Encrypted().Length);                                                                               // the new local copy is kept
        Assert.Equal(DumpBytes, Encoding.UTF8.GetString(gpg.Decrypt(first)));                                              // and the first one is untouched
        Assert.Single(azure.Blobs);
    }

    [BackupToolsFact]
    public async Task A_transient_failure_is_retried_with_a_NEW_blob_name_and_the_later_success_is_what_is_recorded()
    {
        await using var azure = await FakeAzure.StartAsync();
        azure.Force = n => n == 1 ? (503, "ServerBusy") : null;

        var (exit, _, err) = Run(Env(azure));

        Assert.True(exit == 0, err);
        var puts = azure.Snapshot();
        Assert.Equal([503, 201], puts.Select(p => p.Status));
        Assert.NotEqual(puts[0].Path, puts[1].Path);                                                                       // a name is never used twice
        Assert.EndsWith("-a2.dump.gpg", puts[1].Path);
        Assert.Single(azure.Blobs);
        Assert.Equal(puts[1].Path["deploy-db/".Length..], File.ReadAllText(Encrypted().Single() + ".uploaded").Trim());
        Assert.Contains("retrying with a new blob name", err);
        Assert.Equal(2, azure.ImdsCalls);                                                                                  // a fresh token for every attempt
    }

    [BackupToolsFact]
    public async Task When_every_attempt_fails_it_stops_after_the_configured_number_with_distinct_names_and_keeps_the_local_backup()
    {
        await using var azure = await FakeAzure.StartAsync();
        azure.Force = _ => (500, "InternalError");

        var (exit, _, err) = Run(Env(azure));

        Assert.Equal(3, exit);
        var puts = azure.Snapshot();
        Assert.Equal(3, puts.Count);
        Assert.Equal(3, puts.Select(p => p.Path).Distinct().Count());
        Assert.Contains("all 3 attempts failed", err);
        Assert.Single(Encrypted());
        Assert.Empty(azure.Blobs);
    }

    [BackupToolsFact]
    public async Task A_damaged_upload_is_refused_by_the_service_md5_check_and_retried_with_a_new_name()
    {
        await using var azure = await FakeAzure.StartAsync();
        azure.Force = n => n == 1 ? (400, "Md5Mismatch") : null;

        var (exit, _, _) = Run(Env(azure));

        Assert.Equal(0, exit);
        Assert.Equal([400, 201], azure.Snapshot().Select(p => p.Status));
        Assert.Equal(2, azure.Snapshot().Select(p => p.Path).Distinct().Count());
    }

    [BackupToolsFact]
    public async Task The_service_itself_rejects_a_body_that_does_not_match_the_content_md5_so_a_201_is_the_integrity_proof()
    {
        // The fake applies the real rule (400 Md5Mismatch when the bytes and the header disagree). Prove the script's header is the MD5 of the file it sends, byte for byte.
        await using var azure = await FakeAzure.StartAsync();
        Assert.Equal(0, Run(Env(azure)).Exit);
        var put = Assert.Single(azure.Snapshot());
        Assert.Equal(201, put.Status);
        Assert.Equal(Convert.ToBase64String(MD5.HashData(File.ReadAllBytes(Encrypted().Single()))), put.Headers["Content-MD5"]);
    }

    [BackupToolsFact]
    public async Task A_permission_error_is_reported_with_its_cause_and_not_retried()
    {
        await using var azure = await FakeAzure.StartAsync();
        azure.Force = _ => (403, "AuthorizationPermissionMismatch");

        var (exit, _, err) = Run(Env(azure));

        Assert.Equal(3, exit);
        Assert.Contains("authorization failed", err);
        Assert.Contains("AuthorizationPermissionMismatch", err);
        Assert.Contains("AWID Backup Uploader", err);
        Assert.Single(azure.Snapshot());
        Assert.Single(Encrypted());
    }

    [BackupToolsFact]
    public async Task A_401_and_a_refused_request_are_not_retried_either()
    {
        await using var azure = await FakeAzure.StartAsync();
        azure.Force = _ => (401, "AuthenticationFailed");
        Assert.Equal(3, Run(Env(azure)).Exit);
        Assert.Single(azure.Snapshot());

        await using var other = await FakeAzure.StartAsync();
        other.Force = _ => (400, "InvalidHeaderValue");
        Assert.Equal(3, Run(Env(other)).Exit);
        Assert.Single(other.Snapshot());
    }

    [BackupToolsFact]
    public async Task When_the_identity_endpoint_gives_no_token_nothing_is_sent_and_the_local_backup_is_kept()
    {
        await using var azure = await FakeAzure.StartAsync();
        azure.ImdsStatus = 400;

        var (exit, _, err) = Run(Env(azure));

        Assert.Equal(3, exit);
        Assert.Contains("instance metadata service answered 400", err);
        Assert.Empty(azure.Snapshot());
        Assert.Equal(3, azure.ImdsCalls);                                                                                  // it tried each attempt
        Assert.Single(Encrypted());
    }

    [BackupToolsFact]
    public void An_unreachable_blob_endpoint_is_a_transient_failure_that_ends_in_exit_3_with_the_backup_kept()
    {
        var env = Env(null);
        env["AWID_BACKUP_UPLOAD"] = "on";
        env["AWID_BLOB_ENDPOINT"] = "http://127.0.0.1:1";                                                                  // nothing listens there
        env["AWID_IMDS_ENDPOINT"] = "http://127.0.0.1:1";

        var (exit, _, err) = Run(env);

        Assert.Equal(3, exit);
        Assert.Contains("FAILED", err);
        Assert.Single(Encrypted());
    }

    // ---- encryption failures ----------------------------------------------------------------------------------------------------------

    [BackupToolsFact]
    public async Task A_missing_public_key_stops_the_run_before_docker_is_called_and_nothing_is_written()
    {
        await using var azure = await FakeAzure.StartAsync();
        var env = Env(azure);
        env["AWID_BACKUP_GPG_RECIPIENT"] = new string('A', 40);                                                            // well-formed, but not in the key ring

        var (exit, _, err) = Run(env);

        Assert.Equal(1, exit);
        Assert.Contains("is not in", err);
        Assert.False(File.Exists(StubLog));                                                                                // no dump was even asked for
        Assert.Empty(Everything());
        Assert.Empty(azure.Snapshot());
    }

    [BackupToolsFact]
    public async Task When_gpg_cannot_encrypt_the_plaintext_is_discarded_nothing_is_kept_and_nothing_is_uploaded()
    {
        await using var azure = await FakeAzure.StartAsync();
        var env = Env(azure);
        env["AWID_GPG"] = WriteGpgWrapper("fail");

        var (exit, _, err) = Run(env);

        Assert.Equal(1, exit);
        Assert.Contains("gpg could not encrypt", err);
        Assert.Empty(Everything());
        AssertNoPlaintextAnywhere();
        Assert.Empty(azure.Snapshot());
    }

    [BackupToolsFact]
    public async Task Output_that_is_not_an_encrypted_message_is_refused_never_kept_and_never_uploaded()
    {
        await using var azure = await FakeAzure.StartAsync();
        var env = Env(azure);
        env["AWID_GPG"] = WriteGpgWrapper("plain");

        var (exit, _, err) = Run(env);

        Assert.Equal(1, exit);
        Assert.Contains("not encrypted to a public key", err);
        Assert.Empty(Everything());
        AssertNoPlaintextAnywhere();
        Assert.Empty(azure.Snapshot());
    }

    // ---- the dump ---------------------------------------------------------------------------------------------------------------------

    [BackupToolsFact]
    public async Task A_failed_empty_partial_or_unreadable_dump_leaves_nothing_prunes_nothing_and_uploads_nothing()
    {
        Directory.CreateDirectory(Backups);
        for (var i = 1; i <= 4; i++) File.WriteAllText(Path.Combine(Backups, $"awid_deploy-2026010{i}T000000Z-aaaaaaa{i}.dump.gpg"), "old");
        await using var azure = await FakeAzure.StartAsync();

        foreach (var (mode, message) in new[] { ("dump-fails", "pg_dump failed"), ("dump-partial", "pg_dump failed"), ("empty", "empty"), ("restore-fails", "cannot be read back"), ("list-empty", "printed nothing") })
        {
            var env = Env(azure, mode);
            env["AWID_BACKUP_KEEP"] = "2";
            var (exit, output, err) = Run(env);
            Assert.Equal(1, exit);
            Assert.Contains(message, err);
            Assert.DoesNotContain("DATABASE_URL", output + err);
            Assert.Equal(4, Everything().Length);                                                                          // exactly the four old ones: nothing new, nothing removed
        }
        Assert.Empty(azure.Snapshot());
    }

    // ---- retention ------------------------------------------------------------------------------------------------------------------------

    [BackupToolsFact]
    public async Task Only_the_newest_14_encrypted_backups_are_kept_with_their_checksums_and_markers_and_pruning_follows_the_new_one()
    {
        Directory.CreateDirectory(Backups);
        for (var i = 1; i <= 16; i++)
        {
            var old = Path.Combine(Backups, $"awid_deploy-202601{i:00}T000000Z-aaaaaa{i:00}.dump.gpg");
            File.WriteAllText(old, "old"); File.WriteAllText(old + ".sha256", "x"); File.WriteAllText(old + ".uploaded", "y");
            File.SetLastWriteTimeUtc(old, new DateTime(2026, 1, i, 0, 0, 0, DateTimeKind.Utc));
        }
        await using var azure = await FakeAzure.StartAsync();

        var (exit, _, _) = Run(Env(azure));

        Assert.Equal(0, exit);
        var left = Encrypted().Select(Path.GetFileName).ToArray();
        Assert.Equal(14, left.Length);                                                                                     // the new one and the 13 newest old ones
        Assert.Contains("awid_deploy-20260116T000000Z-aaaaaa16.dump.gpg", left);
        Assert.Contains("awid_deploy-20260104T000000Z-aaaaaa04.dump.gpg", left);
        Assert.DoesNotContain("awid_deploy-20260103T000000Z-aaaaaa03.dump.gpg", left);
        Assert.False(File.Exists(Path.Combine(Backups, "awid_deploy-20260101T000000Z-aaaaaa01.dump.gpg.sha256")));
        Assert.False(File.Exists(Path.Combine(Backups, "awid_deploy-20260101T000000Z-aaaaaa01.dump.gpg.uploaded")));
    }

    [BackupToolsFact]
    public async Task Retention_applies_even_when_the_upload_fails_because_the_local_copy_is_what_exists()
    {
        Directory.CreateDirectory(Backups);
        for (var i = 1; i <= 5; i++)
        {
            var old = Path.Combine(Backups, $"awid_deploy-2026010{i}T000000Z-aaaaaaa{i}.dump.gpg");
            File.WriteAllText(old, "old"); File.SetLastWriteTimeUtc(old, new DateTime(2026, 1, i, 0, 0, 0, DateTimeKind.Utc));
        }
        await using var azure = await FakeAzure.StartAsync();
        azure.Force = _ => (403, "UnauthorizedBlobOverwrite");
        var env = Env(azure);
        env["AWID_BACKUP_KEEP"] = "3";

        Assert.Equal(3, Run(env).Exit);

        Assert.Equal(3, Encrypted().Length);
    }

    // ---- settings --------------------------------------------------------------------------------------------------------------------------

    [BackupToolsFact]
    public async Task Unusable_settings_are_refused_before_anything_is_touched()
    {
        await using var azure = await FakeAzure.StartAsync();
        var cases = new (string Key, string Value, string Message)[]
        {
            ("AWID_BACKUP_KEEP", "0", "AWID_BACKUP_KEEP"),
            ("AWID_BACKUP_KEEP", "abc", "AWID_BACKUP_KEEP"),
            ("AWID_PG_CONTAINER", "pg; rm -rf /", "letters, digits"),
            ("AWID_BACKUP_GPG_RECIPIENT", "REPLACE_WITH_THE_40_HEX_DIGIT_FINGERPRINT", "40-hex-digit fingerprint"),
            ("AWID_BACKUP_GPG_RECIPIENT", "someone@example.com", "40-hex-digit fingerprint"),
            ("AWID_BACKUP_UPLOAD", "maybe", "on or off"),
            ("AWID_BACKUP_UPLOAD", "", "on or off"),
            ("AWID_BACKUP_STORAGE_ACCOUNT", "Bad_Account", "storage account name"),
            ("AWID_BACKUP_BLOB_CONTAINER", "../x", "container name"),
            ("AWID_BACKUP_BLOB_PREFIX", "../../etc/", "folder names"),
            ("AWID_BACKUP_UPLOAD_ATTEMPTS", "9", "1 to 5"),
            ("AWID_BLOB_ENDPOINT", "http://evil.example", "https://"),                                                      // a token must never travel over plain http to a remote host
            ("AWID_BLOB_ENDPOINT", "ftp://evil.example", "https://"),
            ("AWID_IMDS_ENDPOINT", "http://evil.example", "instance metadata address"),
            ("AWID_IMDS_ENDPOINT", "https://169.254.169.254", "instance metadata address"),
            ("AWID_BACKUP_GPG_HOMEDIR", "relative/dir", "absolute path"),
        };
        foreach (var (key, value, message) in cases)
        {
            var env = Env(azure);
            env[key] = value;
            var run = key == "AWID_BACKUP_UPLOAD" && value == "" ? RunWithoutVariable(env, key) : Run(env);
            Assert.True(run.Exit == 1 && run.Err.Contains(message), $"{key}={value}: exit {run.Exit}: {run.Err}");
            Assert.False(File.Exists(StubLog), $"{key}={value} reached docker");
            Assert.Empty(azure.Snapshot());
            Assert.Equal(0, azure.ImdsCalls);
        }
    }

    private (int Exit, string Out, string Err) RunWithoutVariable(Dictionary<string, string> env, string key) { env.Remove(key); return Run(env); }

    // ---- static ------------------------------------------------------------------------------------------------------------------------------

    private static string Code() => string.Join('\n', File.ReadAllLines(RepoFile("deploy-vm/awid-db-backup.sh")).Where(l => !l.TrimStart().StartsWith('#')));

    [Fact]
    public void The_script_never_puts_the_token_on_a_command_line_never_traces_and_has_no_password_or_destructive_sql()
    {
        var code = Code();
        Assert.DoesNotMatch(@"\brm\s+-[a-zA-Z]*r", code);                                                                  // never a recursive delete
        Assert.DoesNotMatch(@"(?m)^\s*set\s+-[a-z]*x", code);                                                              // never traced (a trace would print the token)
        Assert.DoesNotMatch(@"(?i)PGPASSWORD|--password|--passphrase", code);
        Assert.DoesNotMatch(@"\b(DROP|DELETE|TRUNCATE|ALTER)\b", code);
        Assert.DoesNotMatch(@"\b(wget|scp|rsync|ssh|nc|az)\s", code);
        // The Authorization header is only ever written into the private header file and handed to curl by file name.
        Assert.Equal(1, Regex.Matches(code, @"Authorization: Bearer").Count);
        Assert.Contains("> \"${WORK}/auth.hdr\"", code);
        Assert.Contains("-H \"@${WORK}/auth.hdr\"", code);
        Assert.Contains("--format=custom", code);
        Assert.Contains("umask 077", code);
        Assert.Contains("If-None-Match: *", code);
        Assert.Contains("Content-MD5", code);
        Assert.Contains("UnauthorizedBlobOverwrite", code);
        Assert.Contains("--encrypt", code);
        Assert.DoesNotContain("--symmetric", code);                                                                        // a passphrase on the VM would defeat the point
    }

    [Fact]
    public void The_script_has_unix_line_endings()
    {
        Assert.DoesNotContain('\r', File.ReadAllText(RepoFile("deploy-vm/awid-db-backup.sh")));
        Assert.Matches(@"(?m)^\*\.sh\s+text eol=lf", File.ReadAllText(RepoFile(".gitattributes")));
    }

    [Fact]
    public void The_units_run_the_script_as_a_sandboxed_one_shot_alert_on_failure_and_catch_up_after_downtime()
    {
        var service = File.ReadAllText(RepoFile("deploy-vm/awid-db-backup.service"));
        var failed = File.ReadAllText(RepoFile("deploy-vm/awid-db-backup-failed.service"));
        var timer = File.ReadAllText(RepoFile("deploy-vm/awid-db-backup.timer"));

        Assert.Contains("Type=oneshot", service);
        Assert.Contains("ExecStart=/usr/local/sbin/awid-db-backup.sh", service);
        Assert.Matches(@"(?m)^EnvironmentFile=/etc/awid/db-backup\.env$", service);                                        // required: no dash
        Assert.Contains("OnFailure=awid-db-backup-failed.service", service);
        Assert.Contains("NoNewPrivileges=true", service);
        Assert.Contains("ProtectSystem=strict", service);
        Assert.Matches(@"(?m)^ReadWritePaths=/var/backups/awid-deploy /etc/awid/backup-gpg$", service);                   // exactly the backups and the public-key home
        Assert.Contains("RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6", service);
        Assert.Matches(@"(?m)^Requires=docker\.service", service);
        Assert.DoesNotMatch(@"(?i)(token|secret|password|passphrase)\s*=", service);                                       // no secret in a unit
        Assert.Contains("-p crit", failed);
        Assert.Contains("awid-db-backup-ALERT", failed);
        Assert.Contains("Persistent=true", timer);
        Assert.Matches(@"OnCalendar=\*-\*-\* \d\d:\d\d:\d\d", timer);
    }

    [Fact]
    public void The_settings_example_has_no_secret_and_its_placeholder_is_refused_by_the_script()
    {
        var example = File.ReadAllText(RepoFile("deploy-vm/db-backup.env.example"));

        Assert.Contains("AWID_BACKUP_GPG_RECIPIENT=REPLACE_WITH_THE_40_HEX_DIGIT_FINGERPRINT", example);
        Assert.Contains("AWID_BACKUP_STORAGE_ACCOUNT=awidbackupexample", example);
        Assert.Contains("AWID_BACKUP_BLOB_CONTAINER=deploy-db", example);
        Assert.DoesNotMatch(@"(?im)^\s*[A-Z_]*(KEY|TOKEN|SECRET|PASSWORD|PASSPHRASE|CONNECTION)[A-Z_]*\s*=\s*\S", example);
        Assert.DoesNotMatch(@"[0-9A-Fa-f]{40}", example);                                                                  // no real fingerprint committed
    }
}
