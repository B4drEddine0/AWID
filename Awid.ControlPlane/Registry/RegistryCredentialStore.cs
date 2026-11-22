using System.Text;
using Awid.ControlPlane.Data;
using Microsoft.EntityFrameworkCore;

namespace Awid.ControlPlane.Registry;

public enum RegistryOpenOutcome
{
    /// <summary>A <c>pending</c> row was inserted; the caller owns the Azure calls for it.</summary>
    Created,

    /// <summary>The user already has an open (<c>pending</c> or <c>active</c>) credential. Nothing was inserted and no attempt was consumed.</summary>
    AlreadyOpen,

    /// <summary>The user has used their hourly issuance budget.</summary>
    RateLimited,

    /// <summary>The registry-wide cap on live credentials is reached.</summary>
    AtCapacity,
}

/// <param name="Credential">The new row (<see cref="RegistryOpenOutcome.Created"/>) or the existing open row (<see cref="RegistryOpenOutcome.AlreadyOpen"/>).</param>
/// <param name="RetryAfter">When a retry can first succeed, for <see cref="RegistryOpenOutcome.RateLimited"/>.</param>
public sealed record RegistryOpenResult(RegistryOpenOutcome Outcome, RegistryCredential? Credential = null, TimeSpan? RetryAfter = null);

/// <param name="PerUserPerHour">Issuance attempts one user may start per rolling hour.</param>
/// <param name="MaxLive">Credentials that may exist in Azure at once: every row that is not <c>closed</c>.</param>
public sealed record RegistryIssuanceLimits(int PerUserPerHour, int MaxLive);

public enum RegistryRevokeOutcome
{
    /// <summary>The credential was open and is now <c>revoking</c>.</summary>
    Revoked,

    /// <summary>It belongs to the caller but was already revoking or closed (idempotent success).</summary>
    AlreadyRevoking,

    /// <summary>No such credential for this user. Deliberately the same answer for "not yours" and "does not exist".</summary>
    NotFound,
}

public sealed record RegistryRevokeResult(RegistryRevokeOutcome Outcome, Guid? CredentialId);

/// <param name="OldestRevoking">How long the longest-waiting <c>revoking</c> row has been waiting, or null when there is none.</param>
public sealed record RegistryCounts(int Pending, int Active, int Revoking, int Closed, TimeSpan? OldestRevoking);

/// <summary>
/// All persistence of registry credentials. Every state change is a compare-and-set on the expected state, so two actors (the request that issued a credential,
/// the janitor, a revoke from the CLI, the operator's revoke-all) can never both win: the loser sees "0 rows" and backs off. No Azure calls happen here and no
/// database transaction is ever held across one.
///
/// "One open credential per user" is enforced twice: by <see cref="OpenAsync"/> under a registry-wide advisory lock, and by the partial unique index
/// <c>ux_registry_credentials_user_open</c>, which holds even if some other writer forgets the lock.
/// </summary>
public sealed class RegistryCredentialStore(AwidDbContext db)
{
    /// <summary>Serializes issuance starts so the per-user, per-hour and registry-wide counts are exact. Held only for the duration of one short transaction.</summary>
    private const long OpenLockKey = 0x4157_4944_5247_0001;

    // ---- issuance ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Decides, atomically, whether <paramref name="userId"/> may start an issuance, in this order: an open credential (409, consumes nothing), the hourly budget
    /// (429), the registry-wide cap (503), otherwise inserts the <c>pending</c> row. An <c>active</c> row already past its expiry does not block: it is moved to
    /// <c>revoking(expired)</c> here and the attempt continues.
    /// </summary>
    public async Task<RegistryOpenResult> OpenAsync(Guid userId, DateTimeOffset now, RegistryIssuanceLimits limits, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({OpenLockKey})", cancellationToken);

        var open = await db.RegistryCredentials.SingleOrDefaultAsync(
            c => c.UserId == userId && (c.State == RegistryCredentialStates.Pending || c.State == RegistryCredentialStates.Active), cancellationToken);
        if (open is not null)
        {
            if (open.State == RegistryCredentialStates.Active && open.ExpiresAt <= now)
            {
                open.State = RegistryCredentialStates.Revoking;
                open.RevokeReason = RegistryRevokeReasons.Expired;
                open.RevokeRequestedAt = now;
                open.NextAttemptAt = now;
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                await transaction.CommitAsync(cancellationToken);
                db.ChangeTracker.Clear();
                return new RegistryOpenResult(RegistryOpenOutcome.AlreadyOpen, open);
            }
        }

        var window = TimeSpan.FromHours(1);
        var recent = await db.RegistryCredentials.AsNoTracking()
            .Where(c => c.UserId == userId && c.RequestedAt > now - window)
            .OrderBy(c => c.RequestedAt)
            .Select(c => c.RequestedAt)
            .ToListAsync(cancellationToken);
        if (recent.Count >= limits.PerUserPerHour)
        {
            // The attempt that makes room is the one that is (count - limit + 1) places from the newest: when it leaves the window, a slot is free.
            var retryAfter = recent[recent.Count - limits.PerUserPerHour] + window - now;
            await transaction.CommitAsync(cancellationToken);   // the expiry transition above, if any, must survive
            db.ChangeTracker.Clear();
            return new RegistryOpenResult(RegistryOpenOutcome.RateLimited, RetryAfter: retryAfter < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : retryAfter);
        }

        if (await db.RegistryCredentials.CountAsync(c => c.State != RegistryCredentialStates.Closed, cancellationToken) >= limits.MaxLive)
        {
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return new RegistryOpenResult(RegistryOpenOutcome.AtCapacity);
        }

        var id = Guid.CreateVersion7(now);
        var row = new RegistryCredential
        {
            Id = id,
            UserId = userId,
            State = RegistryCredentialStates.Pending,
            RequestedAt = now,
            TokenName = RegistryNaming.TokenName(id),
            ScopeMapName = RegistryNaming.ScopeMapName(id),
            PasswordName = RegistryNaming.PasswordName,
            RepositoryPrefix = RegistryNaming.Namespace(userId),
        };
        db.RegistryCredentials.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.IsUniqueViolation())
        {
            // Another writer got a row in despite the lock (the partial unique index is the backstop): report it as the open credential.
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            var winner = await GetOpenAsync(userId, cancellationToken);
            return winner is null
                ? throw new InvalidOperationException("A unique violation on a registry credential was reported but no open credential exists.", e)
                : new RegistryOpenResult(RegistryOpenOutcome.AlreadyOpen, winner);
        }

        db.ChangeTracker.Clear();
        return new RegistryOpenResult(RegistryOpenOutcome.Created, row);
    }

    /// <summary><c>pending</c> → <c>active</c>, once, and only if it is still <c>pending</c>. False means the janitor (or a revoke) got there first: do NOT return the password.</summary>
    public async Task<bool> MarkActiveAsync(Guid id, DateTimeOffset issuedAt, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
        await db.RegistryCredentials
            .Where(c => c.Id == id && c.State == RegistryCredentialStates.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, RegistryCredentialStates.Active)
                .SetProperty(c => c.IssuedAt, issuedAt)
                .SetProperty(c => c.ExpiresAt, expiresAt), cancellationToken) == 1;

    // ---- revocation -------------------------------------------------------------------------------------------------------------

    /// <summary><c>pending</c>/<c>active</c> → <c>revoking</c> for a known id (used after a failed issuance). False when it was not open any more.</summary>
    public async Task<bool> BeginRevokeAsync(Guid id, string reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.RegistryCredentials
            .Where(c => c.Id == id && (c.State == RegistryCredentialStates.Pending || c.State == RegistryCredentialStates.Active))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, RegistryCredentialStates.Revoking)
                .SetProperty(c => c.RevokeReason, reason)
                .SetProperty(c => c.RevokeRequestedAt, now)
                .SetProperty(c => c.NextAttemptAt, now), cancellationToken) == 1;

    /// <summary>
    /// The user's own revoke: a specific credential, or (<paramref name="credentialId"/> null) their current open one. Never reveals whether someone else's id exists.
    /// </summary>
    public async Task<RegistryRevokeResult> RevokeForUserAsync(Guid userId, Guid? credentialId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var row = credentialId is { } id
            ? await db.RegistryCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id && c.UserId == userId, cancellationToken)
            : await GetOpenAsync(userId, cancellationToken);
        if (row is null) return new RegistryRevokeResult(RegistryRevokeOutcome.NotFound, null);

        if (row.State is RegistryCredentialStates.Revoking or RegistryCredentialStates.Closed)
            return new RegistryRevokeResult(RegistryRevokeOutcome.AlreadyRevoking, row.Id);

        return await BeginRevokeAsync(row.Id, RegistryRevokeReasons.RevokedByUser, now, cancellationToken)
            ? new RegistryRevokeResult(RegistryRevokeOutcome.Revoked, row.Id)
            : new RegistryRevokeResult(RegistryRevokeOutcome.AlreadyRevoking, row.Id);   // the janitor moved it between the read and the write
    }

    /// <summary>The operator's kill switch: every open credential becomes <c>revoking(operator)</c>. Returns how many.</summary>
    public async Task<int> RevokeAllOpenAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.RegistryCredentials
            .Where(c => c.State == RegistryCredentialStates.Pending || c.State == RegistryCredentialStates.Active)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, RegistryCredentialStates.Revoking)
                .SetProperty(c => c.RevokeReason, RegistryRevokeReasons.Operator)
                .SetProperty(c => c.RevokeRequestedAt, now)
                .SetProperty(c => c.NextAttemptAt, now), cancellationToken);

    // ---- janitor ----------------------------------------------------------------------------------------------------------------

    /// <summary><c>active</c> rows whose expiry plus <paramref name="grace"/> has passed become <c>revoking(expired)</c>. The password stopped working at expiry; the grace is slack for clock skew.</summary>
    public async Task<int> ExpireDueAsync(DateTimeOffset now, TimeSpan grace, CancellationToken cancellationToken)
    {
        var cutoff = now - grace;
        return await db.RegistryCredentials
            .Where(c => c.State == RegistryCredentialStates.Active && c.ExpiresAt <= cutoff)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, RegistryCredentialStates.Revoking)
                .SetProperty(c => c.RevokeReason, RegistryRevokeReasons.Expired)
                .SetProperty(c => c.RevokeRequestedAt, now)
                .SetProperty(c => c.NextAttemptAt, now), cancellationToken);
    }

    /// <summary><c>pending</c> rows older than <paramref name="timeout"/> (the issuing request died) become <c>revoking(abandoned)</c>, so whatever it created in Azure is deleted.</summary>
    public async Task<int> AbandonStalePendingAsync(DateTimeOffset now, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var cutoff = now - timeout;
        return await db.RegistryCredentials
            .Where(c => c.State == RegistryCredentialStates.Pending && c.RequestedAt <= cutoff)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, RegistryCredentialStates.Revoking)
                .SetProperty(c => c.RevokeReason, RegistryRevokeReasons.Abandoned)
                .SetProperty(c => c.RevokeRequestedAt, now)
                .SetProperty(c => c.NextAttemptAt, now), cancellationToken);
    }

    /// <summary>
    /// Claims up to <paramref name="batch"/> due <c>revoking</c> rows for <paramref name="lease"/> with <c>FOR UPDATE SKIP LOCKED</c>: several Gateway instances can run
    /// the janitor and never take the same row; a crashed instance's claim simply lapses when its lease ends.
    /// </summary>
    public async Task<IReadOnlyList<RegistryCredential>> ClaimDueAsync(DateTimeOffset now, int batch, TimeSpan lease, CancellationToken cancellationToken)
    {
        var utcNow = now.ToUniversalTime();
        var leaseUntil = (now + lease).ToUniversalTime();
        var ids = await db.Database.SqlQuery<Guid>($"""
            UPDATE registry_credentials SET lease_until = {leaseUntil}
            WHERE id IN (
                SELECT id FROM registry_credentials
                WHERE state = 'revoking'
                  AND (next_attempt_at IS NULL OR next_attempt_at <= {utcNow})
                  AND (lease_until IS NULL OR lease_until <= {utcNow})
                ORDER BY next_attempt_at NULLS FIRST, requested_at
                LIMIT {batch}
                FOR UPDATE SKIP LOCKED)
            RETURNING id AS "Value"
            """).ToListAsync(cancellationToken);
        if (ids.Count == 0) return [];
        return await db.RegistryCredentials.AsNoTracking().Where(c => ids.Contains(c.Id)).OrderBy(c => c.RequestedAt).ToListAsync(cancellationToken);
    }

    /// <summary>Records that the Azure token is gone (a 404 counts). Resets the back-off.</summary>
    public async Task<bool> RecordTokenDeletedAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.RegistryCredentials
            .Where(c => c.Id == id && c.State == RegistryCredentialStates.Revoking)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.TokenDeletedAt, c => c.TokenDeletedAt ?? now)
                .SetProperty(c => c.CleanupAttempts, 0)
                .SetProperty(c => c.LastError, (string?)null)
                .SetProperty(c => c.NextAttemptAt, (DateTimeOffset?)null), cancellationToken) == 1;

    /// <summary>Records that the Azure scope map is gone (a 404 counts). Resets the back-off.</summary>
    public async Task<bool> RecordScopeMapDeletedAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.RegistryCredentials
            .Where(c => c.Id == id && c.State == RegistryCredentialStates.Revoking)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ScopeMapDeletedAt, c => c.ScopeMapDeletedAt ?? now)
                .SetProperty(c => c.CleanupAttempts, 0)
                .SetProperty(c => c.LastError, (string?)null)
                .SetProperty(c => c.NextAttemptAt, (DateTimeOffset?)null), cancellationToken) == 1;

    /// <summary><c>revoking</c> → <c>closed</c>, only when BOTH Azure resources are recorded as deleted.</summary>
    public async Task<bool> CloseAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.RegistryCredentials
            .Where(c => c.Id == id && c.State == RegistryCredentialStates.Revoking && c.TokenDeletedAt != null && c.ScopeMapDeletedAt != null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, RegistryCredentialStates.Closed)
                .SetProperty(c => c.ClosedAt, now)
                .SetProperty(c => c.LeaseUntil, (DateTimeOffset?)null)
                .SetProperty(c => c.NextAttemptAt, (DateTimeOffset?)null), cancellationToken) == 1;

    /// <summary>A cleanup step failed: count it, store the sanitized error, schedule the next attempt with exponential back-off and release the lease.</summary>
    public async Task<bool> RecordCleanupFailureAsync(Guid id, string? error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var current = await db.RegistryCredentials.AsNoTracking()
            .Where(c => c.Id == id && c.State == RegistryCredentialStates.Revoking)
            .Select(c => new { c.CleanupAttempts })
            .SingleOrDefaultAsync(cancellationToken);
        if (current is null) return false;

        var attempts = current.CleanupAttempts + 1;
        var next = now + RegistryBackoff.Delay(attempts);
        var text = RegistryErrorText.Sanitize(error);
        var expected = current.CleanupAttempts;
        return await db.RegistryCredentials
            .Where(c => c.Id == id && c.State == RegistryCredentialStates.Revoking && c.CleanupAttempts == expected)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.CleanupAttempts, attempts)
                .SetProperty(c => c.NextAttemptAt, next)
                .SetProperty(c => c.LastError, text)
                .SetProperty(c => c.LeaseUntil, (DateTimeOffset?)null), cancellationToken) == 1;
    }

    // ---- reads ------------------------------------------------------------------------------------------------------------------

    /// <summary>The user's open (<c>pending</c> or <c>active</c>) credential, if any.</summary>
    public Task<RegistryCredential?> GetOpenAsync(Guid userId, CancellationToken cancellationToken) =>
        db.RegistryCredentials.AsNoTracking().SingleOrDefaultAsync(
            c => c.UserId == userId && (c.State == RegistryCredentialStates.Pending || c.State == RegistryCredentialStates.Active), cancellationToken);

    /// <summary>The state of each of the given credentials that has a row (ids without a row are absent from the result). For reconciliation against what Azure lists.</summary>
    public async Task<IReadOnlyDictionary<Guid, string>> GetStatesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return new Dictionary<Guid, string>();
        var list = ids.ToList();
        return await db.RegistryCredentials.AsNoTracking().Where(c => list.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.State, cancellationToken);
    }

    public Task<RegistryCredential?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        db.RegistryCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    /// <summary>Issuance attempts the user started since <paramref name="since"/> (for the status the dashboard and CLI show).</summary>
    public Task<int> CountRequestedSinceAsync(Guid userId, DateTimeOffset since, CancellationToken cancellationToken) =>
        db.RegistryCredentials.CountAsync(c => c.UserId == userId && c.RequestedAt > since, cancellationToken);

    public async Task<RegistryCounts> GetCountsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var byState = await db.RegistryCredentials.GroupBy(c => c.State).Select(g => new { State = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
        int Of(string state) => byState.FirstOrDefault(x => x.State == state)?.Count ?? 0;
        var oldest = await db.RegistryCredentials.Where(c => c.State == RegistryCredentialStates.Revoking).MinAsync(c => c.RevokeRequestedAt, cancellationToken);
        return new RegistryCounts(
            Of(RegistryCredentialStates.Pending), Of(RegistryCredentialStates.Active), Of(RegistryCredentialStates.Revoking), Of(RegistryCredentialStates.Closed),
            oldest is { } since ? now - since : null);
    }

    // ---- operator pause ---------------------------------------------------------------------------------------------------------

    /// <summary>The settings row (a default, unpaused one when it has never been written).</summary>
    public async Task<RegistrySettings> GetSettingsAsync(CancellationToken cancellationToken) =>
        await db.RegistrySettings.AsNoTracking().SingleOrDefaultAsync(s => s.Id == RegistrySettings.SingletonId, cancellationToken)
        ?? new RegistrySettings();

    public async Task SetPausedAsync(bool paused, string? note, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var utc = now.ToUniversalTime();
        DateTimeOffset? pausedAt = paused ? utc : null;
        var trimmed = note is { Length: > 256 } ? note[..256] : note;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO registry_settings (id, issuance_paused, paused_at, note, updated_at)
            VALUES (1, {paused}, {pausedAt}, {trimmed}, {utc})
            ON CONFLICT (id) DO UPDATE SET
                issuance_paused = EXCLUDED.issuance_paused, paused_at = EXCLUDED.paused_at, note = EXCLUDED.note, updated_at = EXCLUDED.updated_at
            """, cancellationToken);
    }
}

/// <summary>Turns an exception message into something safe to store and log: one line, no control characters, at most 512 characters.</summary>
public static class RegistryErrorText
{
    public const int MaxLength = 512;

    public static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var builder = new StringBuilder(Math.Min(text.Length, MaxLength));
        var lastWasSpace = false;
        foreach (var c in text)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                if (!lastWasSpace && builder.Length > 0) builder.Append(' ');
                lastWasSpace = true;
                continue;
            }

            builder.Append(c);
            lastWasSpace = false;
            if (builder.Length >= MaxLength) break;
        }

        return builder.ToString().TrimEnd();
    }
}
