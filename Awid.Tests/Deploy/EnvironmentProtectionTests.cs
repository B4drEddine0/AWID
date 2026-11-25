using System.Security.Cryptography;
using Awid.Deploy;
using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Awid.Tests.Deploy;

/// <summary>
/// The protector itself (the stored form, the legacy form, tampering, a lost key ring, a key ring in a host directory) and the start-up migration that rewrites environments saved in the
/// clear: one row at a time, guarded by what was read, proven to read back, never touching another column, and failing closed.
/// </summary>
public sealed class EnvironmentProtectionTests
{
    private static IEnvironmentProtector NewProtector() => TestEnvironment.NewProtector();

    private static readonly Dictionary<string, string> Sample = new() { ["API_KEY"] = "s3cret-VALUE-1", ["MULTI"] = "line1\nline2 \"quoted\" ünïcode ✓", ["EMPTY"] = "" };

    // ---- the protector -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_protected_environment_is_marked_contains_neither_names_nor_values_and_round_trips_exactly()
    {
        var protector = NewProtector();

        var stored = protector.Protect(Sample);

        Assert.StartsWith("dp1:", stored);
        Assert.True(protector.IsProtected(stored));
        Assert.DoesNotContain("API_KEY", stored);
        Assert.DoesNotContain("s3cret", stored);
        Assert.Equal(Sample, protector.Unprotect(stored));
        Assert.Equal(["API_KEY", "EMPTY", "MULTI"], protector.Names(stored));                    // sorted, names only
        Assert.NotEqual(stored, protector.Protect(Sample));                                       // never deterministic
    }

    [Fact]
    public void An_empty_environment_is_protected_too()
    {
        var protector = NewProtector();

        var stored = protector.Protect(new Dictionary<string, string>());

        Assert.StartsWith("dp1:", stored);
        Assert.Empty(protector.Unprotect(stored));
        Assert.Empty(protector.Names(stored));
    }

    [Fact]
    public void The_legacy_clear_text_form_is_still_read_and_is_recognised_as_not_protected()
    {
        var protector = NewProtector();

        Assert.False(protector.IsProtected("{\"MODE\":\"old\",\"A\":\"1\"}"));
        Assert.Equal(new Dictionary<string, string> { ["MODE"] = "old", ["A"] = "1" }, protector.Unprotect("{\"MODE\":\"old\",\"A\":\"1\"}"));
        Assert.Equal(["A", "MODE"], protector.Names("{\"MODE\":\"old\",\"A\":\"1\"}"));
        Assert.Empty(protector.Unprotect("{}"));
    }

    [Fact]
    public void A_value_protected_by_another_key_ring_cannot_be_opened_and_the_error_never_contains_what_was_protected()
    {
        var stored = NewProtector().Protect(Sample);

        var failure = Assert.Throws<EnvironmentProtectionException>(() => NewProtector().Unprotect(stored));

        Assert.DoesNotContain("s3cret", failure.ToString());
        Assert.DoesNotContain("API_KEY", failure.ToString());
        Assert.Throws<EnvironmentProtectionException>(() => NewProtector().Names(stored));
    }

    [Theory]
    [InlineData("dp1:")]
    [InlineData("dp1:not base64 !!")]
    [InlineData("dp1:AAAA")]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[1,2]")]
    [InlineData("{\"A\":1}")]
    public void Anything_that_is_not_a_protected_or_a_clear_environment_is_refused_not_read_as_empty(string stored)
    {
        Assert.Throws<EnvironmentProtectionException>(() => NewProtector().Unprotect(stored));
    }

    [Fact]
    public void A_tampered_protected_value_is_refused()
    {
        var protector = NewProtector();
        var stored = protector.Protect(Sample);
        var tampered = stored[..^4] + (stored[^4] == 'A' ? "B" : "A") + stored[^3..];

        Assert.Throws<EnvironmentProtectionException>(() => protector.Unprotect(tampered));
    }

    [Fact]
    public void The_self_test_passes_with_a_working_key_ring_and_fails_when_the_key_ring_cannot_work()
    {
        NewProtector().SelfTest();

        var broken = new DataProtectionEnvironmentProtector(new FailingDataProtectionProvider());
        Assert.Throws<EnvironmentProtectionException>(() => broken.SelfTest());
        Assert.Throws<EnvironmentProtectionException>(() => broken.Protect(Sample));              // protecting fails: nothing is ever stored in the clear instead
    }

    private sealed class FailingDataProtectionProvider : IDataProtectionProvider, IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => this;
        public byte[] Protect(byte[] plaintext) => throw new CryptographicException("no key ring");
        public byte[] Unprotect(byte[] protectedData) => throw new CryptographicException("no key ring");
    }

    // ---- the key ring in a host directory -------------------------------------------------------------------------------------------

    private static IEnvironmentProtector OpenWithKeyDirectory(string directory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new DeployOptions { KeyDirectory = directory }));
        services.AddDeployEnvironmentProtection();
        return services.BuildServiceProvider().GetRequiredService<IEnvironmentProtector>();
    }

    [Fact]
    public void The_key_ring_lives_in_the_configured_directory_survives_a_restart_and_a_different_directory_cannot_open_what_it_protected()
    {
        var directory = Path.Combine(Path.GetTempPath(), "awid-keyring-" + Guid.NewGuid().ToString("N"));
        var other = Path.Combine(Path.GetTempPath(), "awid-keyring-" + Guid.NewGuid().ToString("N"));
        try
        {
            var stored = OpenWithKeyDirectory(directory).Protect(Sample);                          // the first process

            Assert.NotEmpty(Directory.GetFiles(directory, "key-*.xml"));                           // the key ring is a file, not a database row
            Assert.Equal(Sample, OpenWithKeyDirectory(directory).Unprotect(stored));               // a new process with the same directory reads it
            Assert.Throws<EnvironmentProtectionException>(() => OpenWithKeyDirectory(other).Unprotect(stored));   // a database backup without the key files is useless
        }
        finally
        {
            foreach (var d in new[] { directory, other }) if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
        }
    }

    [Fact]
    public void A_key_directory_that_cannot_be_written_stops_the_protector_the_self_test_fails_closed()
    {
        var file = Path.Combine(Path.GetTempPath(), "awid-not-a-directory-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "a file, so no directory can be created there");
        try
        {
            Assert.Throws<EnvironmentProtectionException>(() => OpenWithKeyDirectory(Path.Combine(file, "keys")).SelfTest());
        }
        finally { File.Delete(file); }
    }

    // ---- the start-up migration ------------------------------------------------------------------------------------------------------

    private static readonly DateTimeOffset T0 = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);

    private static Deployment Row(string id, string env, string name, string? previousEnv = null, bool stopped = false) => new()
    {
        DeploymentId = id, UserId = Guid.Parse("11111111-aaaa-aaaa-aaaa-111111111111"), Name = name, ImageRef = "r/a@sha256:" + new string('a', 64),
        PublicUrl = $"https://{name}.awid.tech", Status = stopped ? DeploymentRepository.StatusStopped : previousEnv is null ? DeploymentRepository.StatusRunning : DeploymentRepository.StatusUpdating,
        CreatedAt = T0, CreationCompletedAt = T0, StoppedAt = stopped ? T0 : null, DeleteConfirmedAt = stopped ? T0 : null,
        Port = 8080, MemoryMb = 256, CpuCores = 0.25, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = env,
        Revision = previousEnv is null ? 0 : 3, UpdateStartedAt = previousEnv is null ? null : T0,
        PreviousConfigJson = previousEnv is null ? null : new DeploymentConfig("r/old@sha256:" + new string('b', 64), 8081, 128, 0.1, 256, "/old", previousEnv).ToJson(),
    };

    /// <summary>Every column except the two the migration may rewrite, as comparable text.</summary>
    private static string OtherColumns(Deployment d) => string.Join("|", typeof(Deployment).GetProperties()
        .Where(p => p.Name is not (nameof(Deployment.EnvVarsJson) or nameof(Deployment.PreviousConfigJson)))
        .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{p.Name}={p.GetValue(d)}"));

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + exception);
    }

    private static async Task<(PostgresTestDatabase Database, DeployDbContext Db)> OpenAsync(params Deployment[] rows)
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.AddRange(rows);
        await db.SaveChangesAsync();
        return (testDb, db);
    }

    private static async Task<Deployment> ReadAsync(string connectionString, string id)
    {
        await using var db = PostgresDeployDatabase.Open(connectionString);
        return await db.Deployments.AsNoTracking().SingleAsync(d => d.DeploymentId == id);
    }

    [PostgresFact]
    public async Task Legacy_environments_are_rewritten_protected_in_the_deployment_the_saved_previous_configuration_and_deleted_rows_and_nothing_else_changes()
    {
        var protector = NewProtector();
        var already = protector.Protect(new Dictionary<string, string> { ["DONE"] = "yes" });
        var (testDb, db) = await OpenAsync(
            Row("legacy", "{\"API_KEY\":\"s3cret-VALUE-1\"}", "legacy-app"),
            Row("midupdate", "{\"NEW\":\"new-secret\"}", "mid-app", previousEnv: "{\"OLD\":\"old-secret\"}"),   // an interrupted update: the saved copy carries a clear environment too
            Row("deleted", "{\"GONE\":\"gone-secret\"}", "deleted-app", stopped: true),
            Row("protected", already, "protected-app"));
        try
        {
            var before = new Dictionary<string, Deployment>();
            foreach (var id in new[] { "legacy", "midupdate", "deleted", "protected" }) before[id] = await ReadAsync(testDb.ConnectionString, id);

            var rewritten = await EnvironmentEncryptionMigration.RunAsync(db, protector, NullLogger.Instance, default);

            Assert.Equal(3, rewritten);
            var legacy = await ReadAsync(testDb.ConnectionString, "legacy");
            Assert.StartsWith("dp1:", legacy.EnvVarsJson);
            Assert.DoesNotContain("s3cret", legacy.EnvVarsJson);
            Assert.Equal("s3cret-VALUE-1", protector.Unprotect(legacy.EnvVarsJson)["API_KEY"]);

            var mid = await ReadAsync(testDb.ConnectionString, "midupdate");
            Assert.Equal("new-secret", protector.Unprotect(mid.EnvVarsJson)["NEW"]);
            var saved = DeploymentConfig.TryParse(mid.PreviousConfigJson)!;
            Assert.StartsWith("dp1:", saved.EnvVarsJson);                                           // a rollback would otherwise bring clear text back
            Assert.DoesNotContain("old-secret", mid.PreviousConfigJson);
            Assert.Equal("old-secret", protector.Unprotect(saved.EnvVarsJson)["OLD"]);
            Assert.Equal(("r/old@sha256:" + new string('b', 64), 8081, "/old"), (saved.ImageRef, saved.Port, saved.HealthCheckPath));   // the rest of the saved copy is intact

            Assert.Equal("gone-secret", protector.Unprotect((await ReadAsync(testDb.ConnectionString, "deleted")).EnvVarsJson)["GONE"]);
            Assert.Equal(already, (await ReadAsync(testDb.ConnectionString, "protected")).EnvVarsJson);   // byte for byte

            // No other column moved: not the status, the revision, the markers, the limits.
            foreach (var id in before.Keys)
            {
                var after = await ReadAsync(testDb.ConnectionString, id);
                Assert.Equal(OtherColumns(before[id]), OtherColumns(after));
            }
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task The_migration_is_idempotent_a_second_run_reads_and_writes_nothing()
    {
        var protector = NewProtector();
        var (testDb, db) = await OpenAsync(Row("legacy", "{\"A\":\"1\"}", "legacy-app"));
        try
        {
            Assert.Equal(1, await EnvironmentEncryptionMigration.RunAsync(db, protector, NullLogger.Instance, default));
            var afterFirst = (await ReadAsync(testDb.ConnectionString, "legacy")).EnvVarsJson;

            Assert.Equal(0, await EnvironmentEncryptionMigration.RunAsync(db, protector, NullLogger.Instance, default));

            Assert.Equal(afterFirst, (await ReadAsync(testDb.ConnectionString, "legacy")).EnvVarsJson);   // not even re-encrypted
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task A_key_ring_that_cannot_protect_stops_the_migration_with_an_error_and_leaves_every_row_as_it_was()
    {
        var protector = new FlakyProtector(NewProtector()) { FailProtect = true };
        var (testDb, db) = await OpenAsync(Row("legacy", "{\"A\":\"1\"}", "legacy-app"), Row("legacy2", "{\"B\":\"2\"}", "legacy-two"));
        try
        {
            await Assert.ThrowsAsync<EnvironmentProtectionException>(() => EnvironmentEncryptionMigration.RunAsync(db, protector, NullLogger.Instance, default));

            Assert.Equal("{\"A\":\"1\"}", (await ReadAsync(testDb.ConnectionString, "legacy")).EnvVarsJson);
            Assert.Equal("{\"B\":\"2\"}", (await ReadAsync(testDb.ConnectionString, "legacy2")).EnvVarsJson);
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task One_damaged_clear_text_environment_is_logged_without_its_content_and_left_alone_while_the_others_are_protected()
    {
        var protector = NewProtector();
        var (testDb, db) = await OpenAsync(Row("bad", "{this is not json s3cret-damaged", "bad-app"), Row("good", "{\"A\":\"1\"}", "good-app"));
        var logger = new CapturingLogger();
        try
        {
            var rewritten = await EnvironmentEncryptionMigration.RunAsync(db, protector, logger, default);

            Assert.Equal(1, rewritten);
            Assert.Equal("{this is not json s3cret-damaged", (await ReadAsync(testDb.ConnectionString, "bad")).EnvVarsJson);
            Assert.StartsWith("dp1:", (await ReadAsync(testDb.ConnectionString, "good")).EnvVarsJson);
            Assert.Contains(logger.Lines, l => l.Contains("bad"));                                  // by deployment ...
            Assert.DoesNotContain(logger.Lines, l => l.Contains("s3cret-damaged"));                 // ... never with content
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }

    [PostgresFact]
    public async Task A_row_that_changes_while_the_migration_runs_is_not_overwritten_with_a_stale_value_it_is_protected_by_the_next_run()
    {
        var protector = new FlakyProtector(NewProtector());
        var (testDb, db) = await OpenAsync(Row("busy", "{\"OLD\":\"1\"}", "busy-app"));
        try
        {
            protector.OnProtect = () =>
            {
                protector.OnProtect = null;
                using var other = PostgresDeployDatabase.Open(testDb.ConnectionString);
                other.Database.ExecuteSqlRaw("UPDATE deployments SET env_vars_json = '{{\"CHANGED\":\"2\"}}' WHERE deployment_id = 'busy'");   // an update of the user, at the worst moment
            };

            Assert.Equal(0, await EnvironmentEncryptionMigration.RunAsync(db, protector, NullLogger.Instance, default));
            Assert.Equal("{\"CHANGED\":\"2\"}", (await ReadAsync(testDb.ConnectionString, "busy")).EnvVarsJson);   // the user's value survived

            Assert.Equal(1, await EnvironmentEncryptionMigration.RunAsync(db, protector, NullLogger.Instance, default));
            Assert.Equal("2", protector.Unprotect((await ReadAsync(testDb.ConnectionString, "busy")).EnvVarsJson)["CHANGED"]);
        }
        finally { await db.DisposeAsync(); await testDb.DisposeAsync(); }
    }
}
