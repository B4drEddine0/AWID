using Awid.Deploy.Data;
using Awid.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Awid.Tests.Deploy;

/// <summary>
/// The custom domain store against the real database: the migration, the allowance under concurrent claims (the per-user lock), and ONE verified owner per name
/// under concurrent verifications (the unique index). Skipped when AWID_TEST_POSTGRES is unset.
/// </summary>
public sealed class DomainRepositoryPostgresTests
{
    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid UserB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private static CustomDomain Claim(Guid user, string host, string deployment = "d0000000000000000000000000000001") => new()
    {
        Id = Guid.CreateVersion7(), DeploymentId = deployment, UserId = user, Hostname = host, VerificationToken = CustomDomainRules.NewToken(), CreatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task<PostgresTestDatabase> DatabaseAsync()
    {
        var testDb = await PostgresTestDatabase.CreateAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges(), "the model snapshot does not match the entity model");
        return testDb;
    }

    [PostgresFact]
    public async Task Concurrent_claims_of_one_user_never_exceed_the_allowance()
    {
        await using var testDb = await DatabaseAsync();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            return await new DomainRepository(db).TryClaimAsync(Claim(UserA, $"site{i}.example.com"), maxDomains: 3, default);
        })));
        Assert.Equal(3, outcomes.Count(o => o == DomainClaimOutcome.Claimed));
        Assert.Equal(7, outcomes.Count(o => o == DomainClaimOutcome.LimitReached));
    }

    [PostgresFact]
    public async Task Two_accounts_racing_to_verify_one_name_leave_exactly_one_owner()
    {
        await using var testDb = await DatabaseAsync();
        var claims = new[] { Claim(UserA, "shop.example.com"), Claim(UserB, "shop.example.com", "d0000000000000000000000000000002") };
        await using (var db = PostgresDeployDatabase.Open(testDb.ConnectionString))
            foreach (var c in claims) Assert.Equal(DomainClaimOutcome.Claimed, await new DomainRepository(db).TryClaimAsync(c, 5, default));   // pending claims coexist

        for (var round = 0; round < 5; round++)
        {
            var won = await Task.WhenAll(claims.Select(c => Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                return await new DomainRepository(db).TryMarkVerifiedAsync(c.Id, DateTimeOffset.UtcNow, default);
            })));
            Assert.Single(won, w => w);
        }
        await using var check = PostgresDeployDatabase.Open(testDb.ConnectionString);
        Assert.Equal(1, await check.CustomDomains.CountAsync(d => d.Hostname == "shop.example.com" && d.VerifiedAt != null && d.RemovedAt == null));

        // Once removed, the name can be verified by the other claim.
        var owner = await check.CustomDomains.AsNoTracking().SingleAsync(d => d.VerifiedAt != null);
        var repo = new DomainRepository(check);
        await repo.RemoveAsync(owner.Id, "removed by its owner", DateTimeOffset.UtcNow, default);
        Assert.True(await repo.TryMarkVerifiedAsync(claims.Single(c => c.Id != owner.Id).Id, DateTimeOffset.UtcNow, default));
        Assert.Equal(DomainClaimOutcome.VerifiedElsewhere, await repo.TryClaimAsync(Claim(UserA, "shop.example.com"), 5, default));
    }

    [PostgresFact]
    public async Task A_user_cannot_hold_two_open_claims_of_one_name_but_can_claim_it_again_after_removing_it()
    {
        await using var testDb = await DatabaseAsync();
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var repo = new DomainRepository(db);
        var first = Claim(UserA, "shop.example.com");
        Assert.Equal(DomainClaimOutcome.Claimed, await repo.TryClaimAsync(first, 5, default));
        Assert.Equal(DomainClaimOutcome.AlreadyClaimedByYou, await repo.TryClaimAsync(Claim(UserA, "shop.example.com", "d0000000000000000000000000000009"), 5, default));
        await repo.RemoveAsync(first.Id, "removed by its owner", DateTimeOffset.UtcNow, default);
        var second = Claim(UserA, "shop.example.com");
        Assert.Equal(DomainClaimOutcome.Claimed, await repo.TryClaimAsync(second, 5, default));
        Assert.NotEqual(first.VerificationToken, second.VerificationToken);
        Assert.Equal(1, await repo.CountOpenForUserAsync(UserA, default));
    }

    private static async Task<List<CustomDomain>> SeedAsync(string connectionString, Guid user, int count, int max = 10)
    {
        var claims = new List<CustomDomain>();
        await using var db = PostgresDeployDatabase.Open(connectionString);
        var repo = new DomainRepository(db);
        for (var i = 0; i < count; i++)
        {
            var c = Claim(user, $"s{i}.example.com");
            c.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(i - count);
            Assert.Equal(DomainClaimOutcome.Claimed, await repo.TryClaimAsync(c, max, default));
            claims.Add(c);
        }
        return claims;
    }

    [PostgresFact]
    public async Task Concurrent_resumes_never_leave_more_unsuspended_domains_than_the_allowance()
    {
        await using var testDb = await DatabaseAsync();
        var claims = await SeedAsync(testDb.ConnectionString, UserA, 6);
        await using (var db = PostgresDeployDatabase.Open(testDb.ConnectionString))
            foreach (var c in claims) Assert.True(await new DomainRepository(db).SuspendByOwnerAsync(c.Id, DateTimeOffset.UtcNow, default));

        var outcomes = await Task.WhenAll(claims.Select(c => Task.Run(async () =>
        {
            await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
            return await new DomainRepository(db).TryResumeAsync(c.Id, max: 2, default);
        })));
        Assert.Equal(2, outcomes.Count(o => o == ResumeOutcome.Resumed));
        Assert.Equal(4, outcomes.Count(o => o == ResumeOutcome.LimitReached));
        await using var check = PostgresDeployDatabase.Open(testDb.ConnectionString);
        Assert.Equal(2, await check.CustomDomains.CountAsync(d => d.UserId == UserA && d.RemovedAt == null && d.Suspension == null));
    }

    [PostgresFact]
    public async Task A_plan_change_racing_resumes_ends_within_the_allowance_and_never_touches_the_owners_choices()
    {
        await using var testDb = await DatabaseAsync();
        var claims = await SeedAsync(testDb.ConnectionString, UserA, 5);
        await using (var db = PostgresDeployDatabase.Open(testDb.ConnectionString))
        {
            var repo = new DomainRepository(db);
            Assert.True(await repo.SuspendByOwnerAsync(claims[0].Id, DateTimeOffset.UtcNow, default));                 // the owner's choice
            Assert.Equal(4, (await repo.ApplyAllowanceAsync(UserA, 0, CustomDomainSuspensions.PlanLapsed, DateTimeOffset.UtcNow, default)).Count);   // lapsed
        }

        for (var round = 0; round < 5; round++)
        {
            var tasks = claims.Skip(1).Select(c => Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                await new DomainRepository(db).TryResumeAsync(c.Id, max: 2, default);
            })).Append(Task.Run(async () =>
            {
                await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
                await new DomainRepository(db).ApplyAllowanceAsync(UserA, 2, CustomDomainSuspensions.PlanLimit, DateTimeOffset.UtcNow, default);
            }));
            await Task.WhenAll(tasks);

            await using var check = PostgresDeployDatabase.Open(testDb.ConnectionString);
            Assert.True(await check.CustomDomains.CountAsync(d => d.UserId == UserA && d.RemovedAt == null && d.Suspension == null) <= 2);
            Assert.Equal(CustomDomainSuspensions.Owner, (await check.CustomDomains.AsNoTracking().SingleAsync(d => d.Id == claims[0].Id)).Suspension);
        }

        // A renewal with room for everyone resumes what the PLAN suspended, never the owner's choice.
        await using (var db = PostgresDeployDatabase.Open(testDb.ConnectionString))
        {
            await new DomainRepository(db).ApplyAllowanceAsync(UserA, 10, CustomDomainSuspensions.PlanLimit, DateTimeOffset.UtcNow, default);
            Assert.Equal(4, await db.CustomDomains.CountAsync(d => d.UserId == UserA && d.RemovedAt == null && d.Suspension == null));
            Assert.Equal(CustomDomainSuspensions.Owner, (await db.CustomDomains.AsNoTracking().SingleAsync(d => d.Id == claims[0].Id)).Suspension);
        }
    }

    [PostgresFact]
    public async Task Long_texts_are_bounded_to_their_columns_and_a_deletion_returns_what_it_released()
    {
        await using var testDb = await DatabaseAsync();
        var claims = await SeedAsync(testDb.ConnectionString, UserA, 2);
        await using var db = PostgresDeployDatabase.Open(testDb.ConnectionString);
        var repo = new DomainRepository(db);

        var d = (await repo.GetAsync(claims[0].Id, default))!;
        d.LastError = new string('e', 5000);
        d.CertificateDetail = new string('c', 5000);
        d.OwnershipLostSince = DateTimeOffset.UtcNow;
        await repo.SaveStateAsync(d, default);   // would fail with "value too long" without the bound
        var saved = (await repo.GetAsync(d.Id, default))!;
        Assert.Equal(CustomDomainRules.MaxLastError, saved.LastError!.Length);
        Assert.Equal(CustomDomainRules.MaxCertificateDetail, saved.CertificateDetail!.Length);
        Assert.NotNull(saved.OwnershipLostSince);
        Assert.True(await repo.RemoveAsync(claims[1].Id, new string('r', 1000), DateTimeOffset.UtcNow, default));
        Assert.False(await repo.RemoveAsync(claims[1].Id, "again", DateTimeOffset.UtcNow, default));   // idempotent, and says it did nothing
        Assert.Equal(CustomDomainRules.MaxRemovedReason, (await repo.GetAsync(claims[1].Id, default))!.RemovedReason!.Length);

        var released = await repo.RemoveForDeploymentAsync(claims[0].DeploymentId, "deployment deleted", DateTimeOffset.UtcNow, default);
        Assert.Equal([claims[0].Hostname], released.Select(r => r.Hostname));   // the one still open; the removed one is not released twice
        Assert.Empty(await repo.RemoveForDeploymentAsync(claims[0].DeploymentId, "deployment deleted", DateTimeOffset.UtcNow, default));
    }
}
