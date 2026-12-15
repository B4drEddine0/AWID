using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Services;
using Awid.Gateway.ControlPlane;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Admin;

public sealed record AdminReasonRequest(string? Reason, bool? StopDeployments = null);
public sealed record AdminPlanRequest(string? Plan, int? Months, string? Reason);
/// <param name="Plan">Starter, Pro or Business.</param>
/// <param name="Months">1-36, or 0 (the default): until it is deactivated.</param>
public sealed record AdminActivateSubscriptionRequest(string? Plan, int? Months, string? Reason);
/// <param name="Confirm">Must be true: a deactivation is never one call by accident.</param>
public sealed record AdminDeactivateSubscriptionRequest(bool? Confirm, string? Reason, bool? StopDeployments = null);
public sealed record AdminDeleteRequest(string? ConfirmName, string? Reason);
public sealed record AdminSettingRequest(string? Value, string? Reason);

/// <summary>
/// The administration API behind the administration dashboard: <c>/api/admin/*</c>. Every endpoint is behind <see cref="AdminAccess.FilterAsync"/> (server-side role check, cookie
/// session only, CSRF on changes) and every change is written to the append-only admin audit trail in the same unit of work, with who, what, when, the target and the reason.
/// Deployments are reached through the Deploy API's administrator routes; no environment value, credential or stored configuration is ever returned.
/// </summary>
public static class AdminEndpoints
{
    private const int MaxReason = 500;

    public static void MapAdminApi(this WebApplication app)
    {
        // The role check runs FIRST: a non-administrator gets 404 for everything, even a request without the CSRF header, so nothing tells them these endpoints exist.
        var admin = app.MapGroup("/api/admin")
            .AddEndpointFilter(AdminAccess.FilterAsync)
            .AddEndpointFilter(ApiEndpoints.RequireCsrfHeader);

        admin.MapGet("/overview", OverviewAsync);

        admin.MapGet("/users", UsersAsync);
        admin.MapGet("/users/{id:guid}", UserAsync);
        admin.MapPost("/users/{id:guid}/{action:regex(^(deactivate|reactivate|suspend|unsuspend|ban|unban)$)}", UserActionAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
        admin.MapPost("/users/{id:guid}/plan", ChangePlanAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);

        admin.MapPost("/users/{id:guid}/subscription/activate", ActivateSubscriptionAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
        admin.MapPost("/users/{id:guid}/subscription/deactivate", DeactivateSubscriptionAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);

        admin.MapGet("/deployments", DeploymentsAsync);
        admin.MapGet("/deployments/{id}", DeploymentAsync);
        admin.MapPost("/deployments/{id}/{action:regex(^(stop|start|restart)$)}", DeploymentActionAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
        admin.MapPost("/deployments/{id}/delete", DeleteDeploymentAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);

        admin.MapGet("/domains", DomainsAsync);
        admin.MapGet("/domains/{domainId:guid}", DomainAsync);
        admin.MapPost("/domains/{domainId:guid}/release", ReleaseDomainAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);

        admin.MapGet("/logs", LogsAsync);
        admin.MapPost("/billing/events/{id:long}/resolve", ResolveBillingEventAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);

        admin.MapGet("/settings", SettingsAsync);
        admin.MapPut("/settings/{key}", ChangeSettingAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
    }

    private static bool IsDeploymentId(string id) => id.Length == 32 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string? CleanReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? null : new string(reason.Trim().Where(c => !char.IsControl(c)).Take(MaxReason).ToArray());

    private static IResult NeedReason() => Results.ValidationProblem(new Dictionary<string, string[]> { ["reason"] = ["A reason is required for this action (it is recorded in the audit trail)."] });

    private static IResult FromDeploy(DeployAdminAnswer answer) => answer.Ok
        ? Results.Json(answer.Body, statusCode: answer.Status)
        : Results.Problem(answer.Problem, statusCode: answer.Status is >= 400 ? answer.Status : 502);

    public static string AccountStatus(User u) =>
        u.BannedAt is not null ? "banned" : u.DisabledAt is not null ? "deactivated" : u.SuspendedAt is not null ? "suspended" : u.EmailVerifiedAt is null ? "unverified" : "active";

    // ---- overview -----------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> OverviewAsync(HttpContext http, AwidDbContext db, DeployAdminClient deploy, IOptions<GatewayOptions> options, TimeProvider clock, CancellationToken ct)
    {
        var admin = http.Caller();
        var now = clock.GetUtcNow();
        var users = new
        {
            total = await db.Users.CountAsync(ct),
            active30d = await db.UserSessions.Where(s => s.LastSeenAt >= now.AddDays(-30)).Select(s => s.UserId).Distinct().CountAsync(ct),
            new7d = await db.Users.CountAsync(u => u.CreatedAt >= now.AddDays(-7), ct),
            suspended = await db.Users.CountAsync(u => u.SuspendedAt != null, ct),
            banned = await db.Users.CountAsync(u => u.BannedAt != null, ct),
            deactivated = await db.Users.CountAsync(u => u.DisabledAt != null && u.BannedAt == null, ct),
            unverified = await db.Users.CountAsync(u => u.EmailVerifiedAt == null, ct),
        };

        var stats = deploy.Configured ? await deploy.GetAsync("/stats", admin, ct) : null;
        var runtime = deploy.Configured ? await deploy.GetAsync("/runtime", admin, ct) : null;
        var failures = deploy.Configured ? await deploy.GetAsync("/events?type=failures&limit=10", admin, ct) : null;

        var recentAdmin = await db.AdminAuditEvents.AsNoTracking().OrderByDescending(a => a.Id).Take(10)
            .Select(a => new { a.Id, a.CreatedAt, a.AdminEmail, a.Action, a.TargetType, a.TargetId, a.Outcome, a.Reason }).ToListAsync(ct);
        var failedLogins24h = await db.AuditEvents.CountAsync(a => a.Type == AuditTypes.LoginFailed && a.CreatedAt >= now.AddHours(-24), ct);

        var registry = await db.RegistrySettings.AsNoTracking().FirstOrDefaultAsync(ct);
        return Results.Ok(new
        {
            users,
            deployments = stats is { Ok: true } ? stats.Body : null,
            deploymentsProblem = deploy.Configured ? stats?.Problem : "AWID Deploy is not configured on this Gateway.",
            services = new
            {
                gateway = "ok",
                database = "ok",   // this answer was computed from it
                deployApi = !deploy.Configured ? "not_configured" : stats is { Ok: true } ? "ok" : "unreachable",
                runtime = runtime is { Ok: true, Body: { } r } ? r : (object?)null,
                registry = new { enabled = options.Value.Registry.Enabled, issuancePaused = registry?.IssuancePaused ?? false },
                freePreviewConfigured = options.Value.DeployFreePreview.Enabled,
            },
            recentFailures = failures is { Ok: true } ? failures.Body : null,
            recentAdminActions = recentAdmin,
            failedLogins24h,
        });
    }

    // ---- users ----------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> UsersAsync(
        HttpContext http, AwidDbContext db, DeployAdminClient deploy, IOptions<GatewayOptions> options, TimeProvider clock,
        [FromQuery] string? q, [FromQuery] string? status, [FromQuery] string? plan, [FromQuery] int? offset, [FromQuery] int? limit, CancellationToken ct)
    {
        var admin = http.Caller();
        var now = clock.GetUtcNow();
        var query = db.Users.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim().ToLowerInvariant();
            text = text.Length > 100 ? text[..100] : text;
            query = Guid.TryParse(text, out var id) ? query.Where(u => u.Id == id) : query.Where(u => u.Email.Contains(text) || (u.DisplayName != null && u.DisplayName.ToLower().Contains(text)));
        }
        query = status switch
        {
            "active" => query.Where(u => u.DisabledAt == null && u.SuspendedAt == null && u.EmailVerifiedAt != null),
            "unverified" => query.Where(u => u.EmailVerifiedAt == null),
            "suspended" => query.Where(u => u.SuspendedAt != null),
            "deactivated" => query.Where(u => u.DisabledAt != null && u.BannedAt == null),
            "banned" => query.Where(u => u.BannedAt != null),
            _ => query,
        };
        if (!string.IsNullOrWhiteSpace(plan))
        {
            var p = plan.Trim().ToLowerInvariant();
            if (p == "beta") query = query.Where(u => db.BetaEntitlements.Any(b => b.UserId == u.Id && b.Product == "deploy" && b.RevokedAt == null));
            else if (p == "none")
                query = query.Where(u => !db.BetaEntitlements.Any(b => b.UserId == u.Id && b.Product == "deploy" && b.RevokedAt == null)
                    && !db.Subscriptions.Any(s => s.UserId == u.Id && s.StartsAt <= now && s.EndsAt > now && s.CanceledAt == null && SubscriptionStatuses.Granting.Contains(s.Status)));
            else query = query.Where(u => db.Subscriptions.Any(s => s.UserId == u.Id && s.Plan == p && s.StartsAt <= now && s.EndsAt > now && s.CanceledAt == null && SubscriptionStatuses.Granting.Contains(s.Status)));
        }

        var total = await query.CountAsync(ct);
        var page = await query.OrderByDescending(u => u.CreatedAt).Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 50, 1, 200)).ToListAsync(ct);

        // Deployment counts and allocated resources per user, from the Deploy API (one call); absent when it cannot be reached.
        Dictionary<Guid, JsonElement> byUser = [];
        if (deploy.Configured && await deploy.GetAsync("/stats", admin, ct) is { Ok: true, Body: { } stats } && stats.TryGetProperty("byUser", out var list))
            foreach (var row in list.EnumerateArray())
                if (Guid.TryParse(row.GetProperty("userId").GetString(), out var uid)) byUser[uid] = row;

        var resolver = http.RequestServices.GetRequiredService<DeployEntitlementResolver>();
        var subscriptions = await http.RequestServices.GetRequiredService<ManualSubscriptions>().SummariesAsync(page.Select(u => u.Id).ToList(), ct);
        var items = new List<object>();
        foreach (var u in page)
        {
            var entitlement = await resolver.ResolveAsync(u.Id, ct);
            items.Add(new
            {
                u.Id, u.Email, u.DisplayName, u.CreatedAt, u.EmailVerifiedAt, status = AccountStatus(u),
                access = entitlement?.Access ?? "none", plan = entitlement?.Plan, subscription = subscriptions[u.Id],
                isAdmin = options.Value.Admin.IsAdmin(u.Id),
                deployments = byUser.TryGetValue(u.Id, out var d) ? d : (JsonElement?)null,
            });
        }
        return Results.Ok(new { total, items });
    }

    private static async Task<IResult> UserAsync(Guid id, HttpContext http, AwidDbContext db, DeployAdminClient deploy, DeployEntitlementResolver resolver, ManualSubscriptions manual, IOptions<GatewayOptions> options, TimeProvider clock, CancellationToken ct)
    {
        var admin = http.Caller();
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return Results.NotFound();
        var now = clock.GetUtcNow();

        var entitlement = await resolver.ResolveAsync(id, ct);
        var subscription = await manual.SummaryAsync(id, ct);
        var subscriptions = (await db.Subscriptions.AsNoTracking().Where(s => s.UserId == id).OrderByDescending(s => s.CreatedAt).Take(20).ToListAsync(ct))
            .Select(s => (Row: s, View: ManualSubscriptions.View(s, now)))
            .Select(x => new
            {
                x.Row.Id, x.Row.Plan, x.Row.Status, x.Row.Source, x.Row.StartsAt, x.Row.EndsAt, x.Row.CanceledAt, x.Row.ScheduledPlan, x.Row.AmountMinor, x.Row.Currency,
                x.View.State, x.View.ManagedBy, x.View.EndedAt, noEnd = x.View.EndsAt is null,
            }).ToList();
        var beta = await db.BetaEntitlements.AsNoTracking().Where(b => b.UserId == id).Select(b => new { b.Product, b.GrantedAt, b.RevokedAt }).ToListAsync(ct);
        var sessions = await db.UserSessions.AsNoTracking().Where(s => s.UserId == id && s.RevokedAt == null && s.ExpiresAt > now).CountAsync(ct);
        var lastSeen = await db.UserSessions.AsNoTracking().Where(s => s.UserId == id).MaxAsync(s => (DateTimeOffset?)s.LastSeenAt, ct);
        var tokens = await db.AccessTokens.AsNoTracking().Where(t => t.UserId == id && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now)).CountAsync(ct);
        var since = DateOnly.FromDateTime(now.UtcDateTime.AddDays(-30));
        var usage = await db.UsageDaily.AsNoTracking().Where(x => x.UserId == id && x.Day >= since)
            .GroupBy(_ => 1).Select(g => new { computeMinutes = g.Sum(x => x.ComputeMinutes ?? 0), requests = g.Sum(x => x.Requests), bytesOut = g.Sum(x => x.BytesOut) }).FirstOrDefaultAsync(ct);
        var activity = await db.AuditEvents.AsNoTracking().Where(a => a.UserId == id).OrderByDescending(a => a.Id).Take(50)
            .Select(a => new { a.Type, a.CreatedAt, a.IpAddress, a.Detail }).ToListAsync(ct);
        var adminActions = await db.AdminAuditEvents.AsNoTracking().Where(a => a.TargetType == "user" && a.TargetId == id.ToString()).OrderByDescending(a => a.Id).Take(50)
            .Select(a => new { a.Id, a.CreatedAt, a.AdminEmail, a.Action, a.Changes, a.Reason, a.Outcome }).ToListAsync(ct);
        var deployments = deploy.Configured ? await deploy.GetAsync($"/deployments?userId={id:D}&limit=100", admin, ct) : null;

        return Results.Ok(new
        {
            user = new
            {
                u.Id, u.Email, u.DisplayName, u.CreatedAt, u.EmailVerifiedAt, u.DisabledAt, u.SuspendedAt, u.SuspensionReason, u.BannedAt, u.BanReason,
                status = AccountStatus(u), isAdmin = options.Value.Admin.IsAdmin(u.Id),
            },
            entitlement = new { access = entitlement?.Access ?? "none", plan = entitlement?.Plan, limits = entitlement?.Limits },
            subscription, subscriptions, beta,
            sessions = new { active = sessions, lastSeenAt = lastSeen },
            tokens = new { active = tokens },
            usage30d = usage,
            deployments = deployments is { Ok: true } ? deployments.Body : null,
            deploymentsProblem = deployments is { Ok: false } ? deployments.Problem : null,
            activity, adminActions,
        });
    }

    private static async Task<IResult> UserActionAsync(
        Guid id, string action, AdminReasonRequest? body, HttpContext http, AwidDbContext db, AdminAudit audit, AuditLog userAudit, DeployAdminClient deploy, TimeProvider clock, CancellationToken ct)
    {
        var admin = http.Caller();
        var reason = CleanReason(body?.Reason);
        if (reason is null) return NeedReason();   // every account change, also lifting one, is explained in the audit trail
        if (id == admin.UserId && action is "deactivate" or "suspend" or "ban")
            return Results.Problem(statusCode: 409, title: "Administrators cannot deactivate, suspend or ban their own account.");

        var u = await db.Users.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (u is null) return Results.NotFound();
        var now = clock.GetUtcNow();
        var before = AccountStatus(u);
        string auditType;

        switch (action)
        {
            case "deactivate":
                if (u.DisabledAt is not null) return Results.Problem(statusCode: 409, title: "The account is already deactivated.");
                u.DisabledAt = now;
                await RevokeSessionsAsync(db, id, now, ct);
                auditType = AuditTypes.AccountDeactivated;
                break;
            case "reactivate":
                if (u.BannedAt is not null) return Results.Problem(statusCode: 409, title: "The account is banned: unban it instead.");
                if (u.DisabledAt is null) return Results.Problem(statusCode: 409, title: "The account is not deactivated.");
                u.DisabledAt = null;
                auditType = AuditTypes.AccountReactivated;
                break;
            case "suspend":
                if (u.SuspendedAt is not null) return Results.Problem(statusCode: 409, title: "The account is already suspended.");
                u.SuspendedAt = now;
                u.SuspensionReason = reason;
                auditType = AuditTypes.AccountSuspended;
                break;
            case "unsuspend":
                if (u.SuspendedAt is null) return Results.Problem(statusCode: 409, title: "The account is not suspended.");
                u.SuspendedAt = null;
                u.SuspensionReason = null;
                auditType = AuditTypes.AccountUnsuspended;
                break;
            case "ban":
                if (u.BannedAt is not null) return Results.Problem(statusCode: 409, title: "The account is already banned.");
                u.BannedAt = now;
                u.BanReason = reason;
                u.DisabledAt ??= now;
                await RevokeSessionsAsync(db, id, now, ct);
                auditType = AuditTypes.AccountBanned;
                break;
            default:   // unban
                if (u.BannedAt is null) return Results.Problem(statusCode: 409, title: "The account is not banned.");
                u.BannedAt = null;
                u.BanReason = null;
                u.DisabledAt = null;
                auditType = AuditTypes.AccountUnbanned;
                break;
        }

        audit.Record(admin, $"user.{action}", "user", id.ToString(), $"status: {before} -> {AccountStatus(u)}", reason);
        userAudit.Record(auditType, id, admin.IpAddress, reason is null ? null : $"reason: {reason}");
        await db.SaveChangesAsync(ct);

        // A ban stops the account's deployments; a suspension does when asked. Each stop is non-destructive (Start brings it back) and audited with its outcome.
        var stopped = new List<object>();
        if ((action == "ban" && body?.StopDeployments != false) || (action == "suspend" && body?.StopDeployments == true))
            stopped = await StopAllAsync(id, admin, reason, db, audit, deploy, ct);

        return Results.Ok(new { status = AccountStatus(u), stoppedDeployments = stopped });
    }

    private static async Task RevokeSessionsAsync(AwidDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var session in await db.UserSessions.Where(s => s.UserId == userId && s.RevokedAt == null).ToListAsync(ct)) session.RevokedAt = now;
    }

    private static async Task<List<object>> StopAllAsync(Guid userId, AdminCaller admin, string? reason, AwidDbContext db, AdminAudit audit, DeployAdminClient deploy, CancellationToken ct)
    {
        var results = new List<object>();
        if (!deploy.Configured) return results;
        var list = await deploy.GetAsync($"/deployments?userId={userId:D}&limit=200", admin, ct);
        if (list is not { Ok: true, Body: { } body } || !body.TryGetProperty("items", out var items)) return results;
        foreach (var item in items.EnumerateArray())
        {
            var state = item.GetProperty("state").GetString();
            if (state is "stopped" or "deleting" or "deleted") continue;
            var id = item.GetProperty("deploymentId").GetString()!;
            var answer = await deploy.PostAsync($"/deployments/{id}/stop", admin, ct);
            audit.Record(admin, "deployment.stop", "deployment", id, $"owner {userId:D}; stopped with the account", reason, answer.Ok ? "succeeded" : "failed");
            results.Add(new { deploymentId = id, ok = answer.Ok, problem = answer.Problem });
        }
        await db.SaveChangesAsync(ct);
        return results;
    }

    /// <summary>
    /// <c>POST /api/admin/users/{id}/plan</c>: sets or removes (<c>none</c>) the manual plan in one call, the Free plan included. The dashboard uses
    /// <c>subscription/activate</c> and <c>subscription/deactivate</c>; all three change manual subscriptions only, through <see cref="ManualSubscriptions"/>.
    /// </summary>
    private static async Task<IResult> ChangePlanAsync(Guid id, AdminPlanRequest body, HttpContext http, AwidDbContext db, ManualSubscriptions manual, AdminAudit audit, AuditLog userAudit, CancellationToken ct)
    {
        var admin = http.Caller();
        var reason = CleanReason(body.Reason);
        if (reason is null) return NeedReason();
        var target = body.Plan?.Trim().ToLowerInvariant();
        if (target != "none" && !PlanCatalog.IsKnown(target))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["plan"] = [$"Choose one of: none, {string.Join(", ", PlanCatalog.All.Select(p => p.Id))}."] });
        var months = body.Months ?? 1;
        if (months is < 0 or > 36) return BadMonths();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await manual.LockAsync(id, ct)) return Results.NotFound();
        var replaced = await manual.ReplaceAsync(id, target == "none" ? null : target, months, admin, ct);
        audit.Record(admin, "plan.changed", "user", id.ToString(), $"admin plan: {PlansText(replaced)} -> {target}{(target != "none" ? $" ({PeriodText(months)})" : "")}", reason);
        userAudit.Record(AuditTypes.PlanChanged, id, null, $"plan: {target}");
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return Results.Ok(new { plan = target, capacityWarning = target == "none" ? null : await CapacityWarningAsync(target!, http, admin, ct) });
    }

    private static IResult BadMonths() => Results.ValidationProblem(new Dictionary<string, string[]> { ["months"] = ["Between 0 (no end) and 36 months."] });

    private static string PlansText(IReadOnlyList<string> plans) => plans.Count == 0 ? "none" : string.Join(",", plans);

    private static string PeriodText(int months) => months == 0 ? "no end" : $"{months} month(s)";

    /// <summary>What the audit trail says about the account's paid subscription, which an administrator's change never touches.</summary>
    private static string ProviderText(AdminSubscriptionSummary summary) =>
        summary.Provider is { } p ? $"; {p.ManagedBy} subscription ({p.Plan}, {p.State}) not changed" : "";

    /// <summary>
    /// A grant is the administrator's deliberate choice (the Runtime still refuses what it cannot hold, with "no room"); says plainly when the host cannot hold this account at the
    /// plan's limits.
    /// </summary>
    private static async Task<string?> CapacityWarningAsync(string plan, HttpContext http, AdminCaller admin, CancellationToken ct)
    {
        var fit = CapacityGuard.Evaluate(PlanCatalog.Find(plan)!, await CapacityGuard.ReadAsync(http.RequestServices.GetRequiredService<DeployAdminClient>(), admin, ct));
        return fit is { Fits: false } ? fit.Verdict : null;
    }

    /// <summary>
    /// <c>POST /api/admin/users/{id}/subscription/activate</c> <c>{"plan":"pro","months":0,"reason":"..."}</c>: starts a manual subscription to Starter, Pro or Business (replacing a
    /// running manual one), effective at once. No payment is involved and a Paddle subscription is never touched; 409 when the account already has that plan or a higher one through it.
    /// </summary>
    private static async Task<IResult> ActivateSubscriptionAsync(
        Guid id, AdminActivateSubscriptionRequest body, HttpContext http, AwidDbContext db, ManualSubscriptions manual, AdminAudit audit, AuditLog userAudit, CancellationToken ct)
    {
        var admin = http.Caller();
        var reason = CleanReason(body.Reason);
        if (reason is null) return NeedReason();
        if (PlanCatalog.Find(body.Plan?.Trim()) is not { Paid: true } plan)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["plan"] = [$"Choose one of: {string.Join(", ", PlanCatalog.All.Where(p => p.Paid).Select(p => p.Id))}."] });
        var months = body.Months ?? 0;
        if (months is < 0 or > 36) return BadMonths();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await manual.LockAsync(id, ct)) return Results.NotFound();
        var before = await manual.SummaryAsync(id, ct);
        if (before.Manual is { State: SubscriptionStates.Active, EndsAt: null, Legacy: false } same && same.Plan == plan.Id && months == 0)
            return Results.Problem(statusCode: 409, title: $"The {plan.Name} plan is already active and has no end date.");
        // A grant under what the account already pays for would change nothing, yet look as if it had. One that will not renew as it is can be continued by a grant.
        if (before.Provider is { State: SubscriptionStates.Active, ScheduledPlan: null } paid && PlanCatalog.Rank(paid.Plan) >= PlanCatalog.Rank(plan.Id))
            return Results.Problem(statusCode: 409, title: $"The account already has the {PlanCatalog.Find(paid.Plan)?.Name ?? paid.Plan} plan through {paid.ManagedBy}. Nothing was changed.");

        var replaced = await manual.ReplaceAsync(id, plan.Id, months, admin, ct);
        audit.Record(admin, "subscription.activated", "user", id.ToString(), $"manual subscription: {PlansText(replaced)} -> {plan.Id} ({PeriodText(months)}){ProviderText(before)}", reason);
        userAudit.Record(AuditTypes.PlanChanged, id, null, $"plan: {plan.Id}, activated by an administrator");
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return Results.Ok(new { subscription = await manual.SummaryAsync(id, ct), capacityWarning = await CapacityWarningAsync(plan.Id, http, admin, ct) });
    }

    /// <summary>
    /// <c>POST /api/admin/users/{id}/subscription/deactivate</c> <c>{"confirm":true,"reason":"...","stopDeployments":false}</c>: ends the manual subscription at once: nothing new can be
    /// created, started or updated without another paid plan. Running deployments follow the usual grace period of the Deploy API, or stop now when asked (never deleted).
    /// A Paddle subscription is never canceled here: 409 when that is all the account has.
    /// </summary>
    private static async Task<IResult> DeactivateSubscriptionAsync(
        Guid id, AdminDeactivateSubscriptionRequest body, HttpContext http, AwidDbContext db, ManualSubscriptions manual, DeployEntitlementResolver resolver, AdminAudit audit, AuditLog userAudit,
        DeployAdminClient deploy, CancellationToken ct)
    {
        var admin = http.Caller();
        var reason = CleanReason(body.Reason);
        if (reason is null) return NeedReason();
        if (body.Confirm != true)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["confirm"] = ["Confirm the deactivation: the account loses the plan at once."] });

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            if (!await manual.LockAsync(id, ct)) return Results.NotFound();
            var before = await manual.SummaryAsync(id, ct);
            if (before.Manual is null)
                return Results.Problem(statusCode: 409, title: before.Provider is { } p
                    ? $"This subscription is managed by {p.ManagedBy} and cannot be deactivated here. Nothing was changed. Cancel it in the payment provider's dashboard; to block the account now, suspend it."
                    : "The account has no manual subscription to deactivate.");
            var ended = await manual.ReplaceAsync(id, null, 0, admin, ct);
            audit.Record(admin, "subscription.deactivated", "user", id.ToString(), $"manual subscription: {PlansText(ended)} -> none{ProviderText(before)}", reason);
            userAudit.Record(AuditTypes.PlanChanged, id, null, $"plan: {PlansText(ended)}, deactivated by an administrator");
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // Never stop what another plan still pays for.
        var entitled = (await resolver.ResolveAsync(id, ct))?.Access == "subscription";
        var stopped = body.StopDeployments == true && !entitled ? await StopAllAsync(id, admin, reason, db, audit, deploy, ct) : [];
        return Results.Ok(new { subscription = await manual.SummaryAsync(id, ct), stoppedDeployments = stopped });
    }

    // ---- deployments ------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> DeploymentsAsync(
        HttpContext http, AwidDbContext db, DeployAdminClient deploy, TimeProvider clock,
        [FromQuery] string? userId, [FromQuery] string? state, [FromQuery] string? q, [FromQuery] string? plan, [FromQuery] bool? includeDeleted, [FromQuery] int? offset, [FromQuery] int? limit,
        CancellationToken ct)
    {
        var admin = http.Caller();
        if (!deploy.Configured) return Results.Problem("AWID Deploy is not configured on this Gateway.", statusCode: 503);

        // The owner can be given by id or by email.
        Guid? owner = null;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            if (Guid.TryParse(userId, out var parsed)) owner = parsed;
            else
            {
                var email = userId.Trim().ToLowerInvariant();
                owner = await db.Users.Where(u => u.Email == email).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
                if (owner is null) return Results.Ok(new { total = 0, items = Array.Empty<object>() });
            }
        }

        var planFilter = string.IsNullOrWhiteSpace(plan) ? null : plan.Trim().ToLowerInvariant();
        var take = planFilter is null ? Math.Clamp(limit ?? 50, 1, 200) : 200;
        var query = $"/deployments?limit={take}&offset={(planFilter is null ? Math.Max(0, offset ?? 0) : 0)}"
            + (owner is { } o ? $"&userId={o:D}" : "")
            + (string.IsNullOrWhiteSpace(state) ? "" : $"&state={Uri.EscapeDataString(state.Trim())}")
            + (string.IsNullOrWhiteSpace(q) ? "" : $"&q={Uri.EscapeDataString(q.Trim())}")
            + (includeDeleted == true ? "&includeDeleted=true" : "");
        var answer = await deploy.GetAsync(query, admin, ct);
        if (!answer.Ok || answer.Body is not { } body) return FromDeploy(answer);

        var items = body.GetProperty("items").EnumerateArray().ToList();
        var owners = items.Select(i => Guid.Parse(i.GetProperty("userId").GetString()!)).Distinct().ToList();
        var emails = await db.Users.AsNoTracking().Where(u => owners.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => new { u.Email, status = AccountStatus(u) }, ct);
        var resolver = http.RequestServices.GetRequiredService<DeployEntitlementResolver>();
        var plans = new Dictionary<Guid, string?>();
        foreach (var ownerId in owners) plans[ownerId] = (await resolver.ResolveAsync(ownerId, ct))?.Plan;

        var enriched = items
            .Select(i => (Item: i, Owner: Guid.Parse(i.GetProperty("userId").GetString()!)))
            .Where(x => planFilter is null || (plans.GetValueOrDefault(x.Owner) ?? "none") == planFilter)
            .Select(x => new
            {
                deployment = x.Item,
                ownerEmail = emails.TryGetValue(x.Owner, out var e) ? e.Email : null,
                ownerStatus = emails.TryGetValue(x.Owner, out var s) ? s.status : null,
                ownerPlan = plans.GetValueOrDefault(x.Owner),
            }).ToList();
        var total = planFilter is null ? body.GetProperty("total").GetInt32() : enriched.Count;
        if (planFilter is not null) enriched = [.. enriched.Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 50, 1, 200))];
        return Results.Ok(new { total, items = enriched });
    }

    private static async Task<IResult> DeploymentAsync(string id, HttpContext http, AwidDbContext db, DeployAdminClient deploy, CancellationToken ct)
    {
        if (!IsDeploymentId(id)) return Results.NotFound();
        var answer = await deploy.GetAsync($"/deployments/{id}", http.Caller(), ct);
        if (!answer.Ok || answer.Body is not { } body) return FromDeploy(answer);
        var owner = Guid.Parse(body.GetProperty("deployment").GetProperty("userId").GetString()!);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == owner).Select(u => new { u.Id, u.Email }).FirstOrDefaultAsync(ct);
        var adminActions = await db.AdminAuditEvents.AsNoTracking().Where(a => a.TargetType == "deployment" && a.TargetId == id).OrderByDescending(a => a.Id).Take(50)
            .Select(a => new { a.Id, a.CreatedAt, a.AdminEmail, a.Action, a.Changes, a.Reason, a.Outcome }).ToListAsync(ct);
        return Results.Ok(new { detail = body, owner = user, adminActions });
    }

    private static async Task<IResult> DeploymentActionAsync(string id, string action, AdminReasonRequest? body, HttpContext http, AwidDbContext db, AdminAudit audit, AuditLog userAudit, DeployAdminClient deploy, CancellationToken ct)
    {
        if (!IsDeploymentId(id)) return Results.NotFound();
        var admin = http.Caller();
        var reason = CleanReason(body?.Reason);
        if (reason is null) return NeedReason();

        var before = await deploy.GetAsync($"/deployments/{id}", admin, ct);
        if (!before.Ok || before.Body is not { } detail) return FromDeploy(before);
        var deployment = detail.GetProperty("deployment");
        var owner = Guid.Parse(deployment.GetProperty("userId").GetString()!);
        var name = deployment.GetProperty("name").GetString();

        var answer = await deploy.PostAsync($"/deployments/{id}/{action}", admin, ct);
        var outcome = answer.Ok ? (answer.Status == 202 ? "pending" : "succeeded") : answer.Status == 504 ? "pending" : "failed";
        audit.Record(admin, $"deployment.{action}", "deployment", id, $"{name} (owner {owner:D}): {deployment.GetProperty("state").GetString()} -> {action}{(answer.Ok ? "" : $" refused: {answer.Problem}")}", reason, outcome);
        if (answer.Ok) userAudit.Record(AuditTypes.DeployAdminAction, owner, null, $"{action} {name}");
        await db.SaveChangesAsync(ct);
        return FromDeploy(answer);
    }

    // ---- custom domains ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>GET /api/admin/domains</c>: the open custom domain claims, without verification values. <c>?hostname=app.example.com</c> looks up exactly that name;
    /// otherwise <c>q</c> (part of the name), <c>status</c>, <c>offset</c> and <c>limit</c> page through all of them. Each claim carries its owner's email and account
    /// status, as the deployment lists do.
    /// </summary>
    private static async Task<IResult> DomainsAsync(HttpContext http, AwidDbContext db, DeployAdminClient deploy, [FromQuery] string? hostname, [FromQuery] string? q,
        [FromQuery] string? status, [FromQuery] int? offset, [FromQuery] int? limit, CancellationToken ct)
    {
        if (!deploy.Configured) return Results.Problem("AWID Deploy is not configured on this Gateway.", statusCode: 503);
        var path = !string.IsNullOrWhiteSpace(hostname)
            ? $"/domains?hostname={Uri.EscapeDataString(hostname.Trim())}"
            : $"/domains?offset={Math.Max(0, offset ?? 0)}&limit={Math.Clamp(limit ?? 50, 1, 100)}"
              + (string.IsNullOrWhiteSpace(q) ? "" : $"&q={Uri.EscapeDataString(q.Trim())}")
              + (string.IsNullOrWhiteSpace(status) ? "" : $"&status={Uri.EscapeDataString(status.Trim())}");
        var answer = await deploy.GetAsync(path, http.Caller(), ct);
        if (!answer.Ok || answer.Body is not { } body) return FromDeploy(answer);

        var claims = body.GetProperty("claims").EnumerateArray().ToList();
        var owners = claims.Select(c => Guid.Parse(c.GetProperty("userId").GetString()!)).Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => owners.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => new { u.Email, status = AccountStatus(u) }, ct);
        return Results.Ok(new
        {
            hostname = body.TryGetProperty("hostname", out var h) ? h.GetString() : null,
            total = body.GetProperty("total").GetInt32(),
            offset = body.GetProperty("offset").GetInt32(),
            limit = body.GetProperty("limit").GetInt32(),
            items = claims.Select(c =>
            {
                var owner = Guid.Parse(c.GetProperty("userId").GetString()!);
                var user = users.GetValueOrDefault(owner);
                return new { domain = c, ownerEmail = user?.Email, ownerStatus = user?.status };
            }),
        });
    }

    /// <summary><c>GET /api/admin/domains/{domainId}</c>: one claim (also once released), its owner, and the administrative actions taken on it.</summary>
    private static async Task<IResult> DomainAsync(Guid domainId, HttpContext http, AwidDbContext db, DeployAdminClient deploy, CancellationToken ct)
    {
        if (!deploy.Configured) return Results.Problem("AWID Deploy is not configured on this Gateway.", statusCode: 503);
        var answer = await deploy.GetAsync($"/domains/{domainId:D}", http.Caller(), ct);
        if (!answer.Ok || answer.Body is not { } body) return FromDeploy(answer);
        var owner = Guid.Parse(body.GetProperty("userId").GetString()!);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == owner).Select(u => new { u.Id, u.Email }).FirstOrDefaultAsync(ct);
        var target = domainId.ToString("D");
        var adminActions = await db.AdminAuditEvents.AsNoTracking().Where(a => a.TargetType == "custom_domain" && a.TargetId == target).OrderByDescending(a => a.Id).Take(50)
            .Select(a => new { a.Id, a.CreatedAt, a.AdminEmail, a.Action, a.Changes, a.Reason, a.Outcome }).ToListAsync(ct);
        return Results.Ok(new { domain = body, owner = user, adminActions });
    }

    /// <summary>
    /// <c>POST /api/admin/domains/{domainId}/release</c> <c>{"reason": "..."}</c>: releases a custom domain claim (for example when the name changed hands and its new
    /// owner cannot claim it). The claim is removed, the name leaves its deployment's route (at once, or by the monitor if the Runtime Manager did not confirm), and
    /// the release is recorded in the administrators' audit trail, the owner's activity and the deployment's history. A reason is required.
    /// </summary>
    private static async Task<IResult> ReleaseDomainAsync(Guid domainId, AdminReasonRequest? body, HttpContext http, AwidDbContext db, AdminAudit audit, AuditLog userAudit, DeployAdminClient deploy, CancellationToken ct)
    {
        var admin = http.Caller();
        var reason = CleanReason(body?.Reason);
        if (reason is null) return NeedReason();
        if (!deploy.Configured) return Results.Problem("AWID Deploy is not configured on this Gateway.", statusCode: 503);

        var answer = await deploy.PostAsync($"/domains/{domainId:D}/release", admin, ct);
        if (answer.Ok && answer.Body is { ValueKind: JsonValueKind.Object } body2 && body2.TryGetProperty("released", out var released))
        {
            var hostname = released.GetProperty("hostname").GetString();
            var owner = Guid.Parse(released.GetProperty("userId").GetString()!);
            var routeUpdated = body2.TryGetProperty("routeUpdated", out var r) && r.ValueKind == JsonValueKind.True;
            audit.Record(admin, "domain.release", "custom_domain", domainId.ToString("D"),
                $"{hostname} released from deployment {released.GetProperty("deploymentId").GetString()} (owner {owner:D}); route {(routeUpdated ? "updated" : "update pending")}",
                reason, routeUpdated ? "succeeded" : "pending");
            userAudit.Record(AuditTypes.DeployAdminAction, owner, null, $"release custom domain {hostname}");
        }
        else
        {
            audit.Record(admin, "domain.release", "custom_domain", domainId.ToString("D"), $"refused: {answer.Problem ?? answer.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)}", reason, "failed");
        }
        await db.SaveChangesAsync(ct);
        return FromDeploy(answer);
    }

    private static async Task<IResult> DeleteDeploymentAsync(string id, AdminDeleteRequest body, HttpContext http, AwidDbContext db, AdminAudit audit, AuditLog userAudit, DeployAdminClient deploy, CancellationToken ct)
    {
        if (!IsDeploymentId(id)) return Results.NotFound();
        var admin = http.Caller();
        var reason = CleanReason(body.Reason);
        if (reason is null) return NeedReason();

        var before = await deploy.GetAsync($"/deployments/{id}", admin, ct);
        if (!before.Ok || before.Body is not { } detail) return FromDeploy(before);
        var deployment = detail.GetProperty("deployment");
        var name = deployment.GetProperty("name").GetString();
        var owner = Guid.Parse(deployment.GetProperty("userId").GetString()!);
        // An explicit confirmation: the administrator types the deployment's name. A permanent delete is never one click.
        if (!string.Equals(body.ConfirmName?.Trim(), name, StringComparison.Ordinal))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["confirmName"] = ["Type the deployment's name exactly to confirm the permanent delete."] });

        var answer = await deploy.DeleteAsync(id, admin, ct);
        var status = answer.Body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("status", out var s) ? s.GetString() : null;
        audit.Record(admin, "deployment.delete", "deployment", id, $"{name} (owner {owner:D}) permanently deleted: {status ?? answer.Problem}", reason,
            status == "removed" ? "succeeded" : status is "deleting" or "still_present" || answer.Status == 504 ? "pending" : "failed");
        if (status is not null) userAudit.Record(AuditTypes.DeployOperatorRemoved, owner, null, $"{name} {status}");
        await db.SaveChangesAsync(ct);
        return answer.Ok || answer.Status == 502 ? Results.Json(answer.Body, statusCode: answer.Status) : FromDeploy(answer);
    }

    // ---- logs -------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The searchable logs: <c>source=account</c> (sign-ins, registrations, tokens, account and plan changes: the audit events), <c>admin</c> (the administrators' audit trail) or
    /// <c>deployment</c> (the deployments' activity history, incl. runtime failures, from the Deploy API). Newest first; <c>before</c> pages back.
    /// </summary>
    private static async Task<IResult> LogsAsync(
        HttpContext http, AwidDbContext db, DeployAdminClient deploy,
        [FromQuery] string? source, [FromQuery] string? q, [FromQuery] string? type, [FromQuery] string? userId, [FromQuery] long? before, [FromQuery] int? limit,
        [FromQuery] bool? attention, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 100, 1, 500);
        Guid? user = Guid.TryParse(userId, out var parsed) ? parsed : null;
        var text = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToLowerInvariant() is var t && t.Length > 100 ? t[..100] : q.Trim().ToLowerInvariant();

        switch (source)
        {
            case "billing":
            {
                // Payment provider events (webhooks and reconciliation): what each did, and the problems that need an administrator (attention=true: unresolved ones).
                var query = db.PaymentProviderEvents.AsNoTracking().AsQueryable();
                if (before is { } b) query = query.Where(e => e.Id < b);
                if (!string.IsNullOrWhiteSpace(type)) query = query.Where(e => e.EventType.StartsWith(type));
                if (user is { } uid) query = query.Where(e => e.UserId == uid);
                if (attention == true) query = query.Where(e => PaymentEventOutcomes.NeedsAttention.Contains(e.Outcome) && e.ResolvedAt == null);
                if (text is not null) query = query.Where(e => e.EventId.ToLower().Contains(text) || (e.Detail != null && e.Detail.ToLower().Contains(text))
                    || (e.ProviderSubscriptionRef != null && e.ProviderSubscriptionRef.Contains(text)) || (e.ProviderTransactionRef != null && e.ProviderTransactionRef.Contains(text)));
                return Results.Ok(await query.OrderByDescending(e => e.Id).Take(take).ToListAsync(ct));
            }
            case "admin":
            {
                var query = db.AdminAuditEvents.AsNoTracking().AsQueryable();
                if (before is { } b) query = query.Where(a => a.Id < b);
                if (!string.IsNullOrWhiteSpace(type)) query = query.Where(a => a.Action.StartsWith(type));
                if (user is { } uid) query = query.Where(a => a.AdminUserId == uid || (a.TargetType == "user" && a.TargetId == uid.ToString()));
                if (text is not null) query = query.Where(a => a.TargetId.Contains(text) || a.AdminEmail.Contains(text) || (a.Changes != null && a.Changes.ToLower().Contains(text)) || (a.Reason != null && a.Reason.ToLower().Contains(text)));
                return Results.Ok(await query.OrderByDescending(a => a.Id).Take(take).ToListAsync(ct));
            }
            case "deployment":
            {
                if (!deploy.Configured) return Results.Problem("AWID Deploy is not configured on this Gateway.", statusCode: 503);
                var path = $"/events?limit={take}" + (before is { } b ? $"&before={b}" : "") + (user is { } uid ? $"&userId={uid:D}" : "")
                    + (string.IsNullOrWhiteSpace(type) ? "" : $"&type={Uri.EscapeDataString(type.Trim())}") + (text is null ? "" : $"&q={Uri.EscapeDataString(text)}");
                return FromDeploy(await deploy.GetAsync(path, http.Caller(), ct));
            }
            default:
            {
                var query = db.AuditEvents.AsNoTracking().AsQueryable();
                if (before is { } b) query = query.Where(a => a.Id < b);
                if (!string.IsNullOrWhiteSpace(type)) query = query.Where(a => a.Type.StartsWith(type));
                if (user is { } uid) query = query.Where(a => a.UserId == uid);
                if (text is not null) query = query.Where(a => a.Type.Contains(text) || (a.Detail != null && a.Detail.ToLower().Contains(text)) || (a.IpAddress != null && a.IpAddress.Contains(text)));
                var rows = await query.OrderByDescending(a => a.Id).Take(take).Select(a => new { a.Id, a.Type, a.UserId, a.IpAddress, a.Detail, a.CreatedAt }).ToListAsync(ct);
                var ids = rows.Where(r => r.UserId != null).Select(r => r.UserId!.Value).Distinct().ToList();
                var emails = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Email, ct);
                return Results.Ok(rows.Select(r => new { r.Id, r.Type, r.UserId, email = r.UserId is { } x && emails.TryGetValue(x, out var e) ? e : null, r.IpAddress, r.Detail, r.CreatedAt }));
            }
        }
    }

    /// <summary>Marks a billing problem resolved (for example: the duplicate payment was refunded in the provider's dashboard). The reason is recorded in the audit trail.</summary>
    private static async Task<IResult> ResolveBillingEventAsync(long id, AdminReasonRequest body, HttpContext http, AwidDbContext db, AdminAudit audit, TimeProvider clock, CancellationToken ct)
    {
        var admin = http.Caller();
        var reason = CleanReason(body?.Reason);
        if (reason is null) return NeedReason();
        var row = await db.PaymentProviderEvents.FirstOrDefaultAsync(e => e.Id == id, ct);
        if (row is null) return Results.NotFound();
        if (row.ResolvedAt is not null) return Results.Ok(new { row.Id, row.ResolvedAt, row.ResolvedBy });
        row.ResolvedAt = clock.GetUtcNow();
        row.ResolvedBy = admin.Email;
        audit.Record(admin, "billing.event.resolved", "billing_event", id.ToString(), $"{row.Provider} {row.EventId} ({row.Outcome}) resolved", reason);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { row.Id, row.ResolvedAt, row.ResolvedBy });
    }

    // ---- settings ---------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> SettingsAsync(HttpContext http, PlatformSettings settings, DeployAdminClient deploy, IOptions<GatewayOptions> options, CancellationToken ct)
    {
        var values = await settings.GetAllAsync(ct);
        var capacity = await CapacityGuard.ReadAsync(deploy, http.Caller(), ct);
        return Results.Ok(new
        {
            settings = PlatformSettings.Definitions.Select(d => new { d.Key, d.Kind, d.Label, d.Description, d.Default, value = values[d.Key] }),
            capacity,
            planCapacity = PlanCatalog.All.Select(p => CapacityGuard.Evaluate(p, capacity)),
            // What the deployment's configuration decides; shown, not changeable here.
            configuration = new { freePreviewEnabled = options.Value.DeployFreePreview.Enabled, registryEnabled = options.Value.Registry.Enabled, administrators = options.Value.Admin.ParsedUserIds().Count },
        });
    }

    private static async Task<IResult> ChangeSettingAsync(string key, AdminSettingRequest body, HttpContext http, AwidDbContext db, PlatformSettings settings, AdminAudit audit, DeployAdminClient deploy, CancellationToken ct)
    {
        var admin = http.Caller();
        var reason = CleanReason(body.Reason);
        if (reason is null) return NeedReason();
        if (PlatformSettings.Problem(key, body.Value) is { } problem) return Results.ValidationProblem(new Dictionary<string, string[]> { ["value"] = [problem] });

        // Offering a plan is refused unless the Runtime's configured capacity holds ONE account at that plan's limits. Fails closed.
        var offered = PlanCatalog.All.FirstOrDefault(p => key == PlatformSettings.PlanAvailable(p.Id));
        if (offered is not null && body.Value == "true")
        {
            var fit = CapacityGuard.Evaluate(offered, await CapacityGuard.ReadAsync(deploy, admin, ct));
            if (!fit.Fits)
            {
                audit.Record(admin, "setting.changed", "setting", key, $"refused: -> true ({fit.Verdict})", reason, "failed");
                await db.SaveChangesAsync(ct);
                return Results.Problem(fit.Verdict + " Add Runtime capacity (Runtime:Capacity:*) first.", statusCode: 409, title: "Not enough capacity for this plan");
            }
        }
        var previous = await settings.StageAsync(key, body.Value!, admin.UserId, ct);
        audit.Record(admin, "setting.changed", "setting", key, $"{previous} -> {body.Value}", reason);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { key, value = body.Value });
    }
}
