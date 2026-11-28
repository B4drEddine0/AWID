using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Awid.Tests.Deploy;

/// <summary>Build-variable names against the real database: the column, and the repository's rules for keeping, replacing and restoring them. Skipped when AWID_TEST_POSTGRES is unset.</summary>
public sealed class DeployBuildVariablesPostgresTests
{
    private const string Id = "a1b2c3d4a1b2c3d4a1b2c3d4a1b2c3d4";
    private static readonly Guid User = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string Image = "registry.example.com/22222222-2222-2222-2222-222222222222/app@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string A = "{\"args\":[\"A\"],\"secrets\":[]}";
    private const string B = "{\"args\":[\"B\"],\"secrets\":[]}";

    [PostgresFact]
    public async Task Names_survive_environment_changes_follow_an_update_and_return_with_a_rollback()
    {
        await using var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        db.Deployments.Add(new Deployment
        {
            DeploymentId = Id, UserId = User, Name = "test-app", ImageRef = Image, PublicUrl = "https://test-app.awid.tech", Status = DeploymentRepository.StatusRunning,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1), CreationCompletedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Port = 8080, MemoryMb = 256, CpuCores = 0.25, DiskMb = 512, HealthCheckPath = "/health", EnvVarsJson = "dp1:v1", BuildVarsJson = A,
        });
        await db.SaveChangesAsync();
        var repo = new DeploymentRepository(db);

        var env = await repo.TryBeginUpdateAsync(Id, User, null, DateTimeOffset.UtcNow, CancellationToken.None, environment: new EnvironmentChange("dp1:v1", null, "dp1:v2", null));
        Assert.Equal(A, env.Next!.BuildVarsJson);
        Assert.True(await repo.CompleteUpdateAsync(Id, env.Revision, DateTimeOffset.UtcNow, DeploymentRepository.StatusRunning, CancellationToken.None));

        var kept = await repo.TryBeginUpdateAsync(Id, User, new DeploymentConfig(Image, 8080, 256, 0.25, 512, "/health", "dp1:v2"), DateTimeOffset.UtcNow, CancellationToken.None, keepEnvironment: true);
        Assert.Equal(A, kept.Next!.BuildVarsJson);                     // an update that reports none keeps what is recorded
        Assert.True(await repo.CompleteUpdateAsync(Id, kept.Revision, DateTimeOffset.UtcNow, DeploymentRepository.StatusRunning, CancellationToken.None));

        var replaced = await repo.TryBeginUpdateAsync(Id, User, new DeploymentConfig(Image, 8080, 256, 0.25, 512, "/health", "dp1:v2", null, B), DateTimeOffset.UtcNow, CancellationToken.None, keepEnvironment: true);
        Assert.Equal(B, replaced.Next!.BuildVarsJson);
        Assert.True(await repo.RollbackUpdateAsync(Id, replaced.Revision, DeploymentRepository.StatusRunning, "the new version never became healthy", CancellationToken.None));

        await using var read = PostgresDeployDatabase.Open(testDb.ConnectionString);
        Assert.Equal(A, (await read.Deployments.AsNoTracking().SingleAsync()).BuildVarsJson);
    }
}
