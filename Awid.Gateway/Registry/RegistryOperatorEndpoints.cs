using System.Text;
using System.Text.Json;
using Awid.ControlPlane.Data;
using Awid.ControlPlane.Registry;
using Awid.ControlPlane.Services;
using Awid.Gateway.ControlPlane;
using Microsoft.Extensions.Options;

namespace Awid.Gateway.Registry;

/// <summary>An optional operator note stored with a pause. Not shown to users.</summary>
public sealed record RegistryPauseRequest(string? Note);

/// <summary>
/// The operator's controls over the registry credential feature. Authenticated with the same operator token as the beta and subscription endpoints
/// (<c>Authorization: Bearer</c>, compared in constant time with <c>Gateway:OperatorTokenSha256</c>), so a user's session or CLI token never reaches them, and they answer
/// 404 when no operator token is configured or the registry is not enabled.
///
/// <list type="bullet">
///   <item><c>GET /api/operator/registry</c>: the pause flag, credential counts by state, how long the longest-waiting revocation has waited, and when the janitor and reconcile last ran.</item>
///   <item><c>POST /api/operator/registry/pause</c> and <c>/resume</c>: the pause lives in the database, so it survives a restart and applies to every Gateway instance at once. It stops NEW issuance
///   only; users can still revoke their own credentials, and credentials already issued keep working until they expire or are revoked.</item>
///   <item><c>POST /api/operator/registry/revoke-all</c>: every pending or active credential becomes revoking (reason <c>operator</c>) and the janitor is woken, so the passwords stop
///   working as the Azure tokens are deleted. An issuance in flight loses its race and returns no password. Pause first if new issuance must not follow it.</item>
/// </list>
/// Every action is audited (no user, the caller's address, no secret) and counted in the metrics.
/// </summary>
public static class RegistryOperatorEndpoints
{
    private const int MaxBodyChars = 8192;

    public static void MapOperatorRegistryApi(this WebApplication app)
    {
        app.MapGet("/api/operator/registry", StatusAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
        app.MapPost("/api/operator/registry/pause", PauseAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
        app.MapPost("/api/operator/registry/resume", ResumeAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
        app.MapPost("/api/operator/registry/revoke-all", RevokeAllAsync).RequireRateLimiting(GatewayApplication.SensitivePolicy);
    }

    /// <summary>The operator token (401/404), then the feature switch (404). Returns null when the call may proceed.</summary>
    private static IResult? Authorize(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value;
        if (OperatorBetaEndpoints.AuthOperator(http, options, http.RequestServices.GetRequiredService<ILoggerFactory>()) is { } reject) return reject;
        http.Response.Headers.CacheControl = "no-store";
        return options.Registry.Enabled ? null : Results.NotFound();
    }

    private static string? Ip(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    private static async Task<IResult> StatusAsync(HttpContext http, RegistryCredentialStore store, RegistryJanitorState janitor, TimeProvider clock, IOptions<GatewayOptions> options, CancellationToken ct)
    {
        if (Authorize(http) is { } rejected) return rejected;

        var now = clock.GetUtcNow();
        var settings = await store.GetSettingsAsync(ct);
        var counts = await store.GetCountsAsync(now, ct);
        var registry = options.Value.Registry;
        return Results.Ok(new
        {
            paused = settings.IssuancePaused,
            pausedAt = settings.PausedAt,
            note = settings.Note,
            counts = new { pending = counts.Pending, active = counts.Active, revoking = counts.Revoking, closed = counts.Closed, live = counts.Pending + counts.Active + counts.Revoking },
            oldestRevokingSeconds = counts.OldestRevoking is { } age ? (long)age.TotalSeconds : (long?)null,
            maxLiveCredentials = registry.MaxLiveCredentials,
            janitor = new
            {
                lastPassAt = janitor.LastPassAt,
                lastReconcileAt = janitor.LastReconcileAt,
                lastReconcileLeaked = janitor.LastReconcileLeaked,
                lastReconcileUnknown = janitor.LastReconcileUnknown,
            },
        });
    }

    private static async Task<IResult> PauseAsync(HttpContext http, RegistryCredentialStore store, AwidDbContext db, AuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (Authorize(http) is { } rejected) return rejected;

        // The body is optional ({"note": "why"}). It may arrive chunked (no Content-Length), so it is read, bounded, rather than inferred from a header.
        string? note = null;
        var buffer = new char[MaxBodyChars + 1];
        using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8))
        {
            var read = await reader.ReadBlockAsync(buffer.AsMemory(), ct);
            if (read > MaxBodyChars) return Results.BadRequest(new { error = "The body is too large." });
            if (read > 0 && !string.IsNullOrWhiteSpace(new string(buffer, 0, read)))
            {
                try
                {
                    note = JsonSerializer.Deserialize<RegistryPauseRequest>(new string(buffer, 0, read), JsonSerializerOptions.Web)?.Note;
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = "The body must be JSON like {\"note\": \"why\"}." });
                }
            }
        }

        await store.SetPausedAsync(true, RegistryErrorText.Sanitize(note), clock.GetUtcNow(), ct);
        await AuditAsync(audit, db, AuditTypes.RegistryPaused, Ip(http), null, ct);
        return Results.Ok(new { paused = true });
    }

    private static async Task<IResult> ResumeAsync(HttpContext http, RegistryCredentialStore store, AwidDbContext db, AuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (Authorize(http) is { } rejected) return rejected;

        await store.SetPausedAsync(false, null, clock.GetUtcNow(), ct);
        await AuditAsync(audit, db, AuditTypes.RegistryResumed, Ip(http), null, ct);
        return Results.Ok(new { paused = false });
    }

    private static async Task<IResult> RevokeAllAsync(
        HttpContext http, RegistryCredentialStore store, AwidDbContext db, AuditLog audit, RegistryJanitorSignal janitor, RegistryMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (Authorize(http) is { } rejected) return rejected;

        var revoked = await store.RevokeAllOpenAsync(clock.GetUtcNow(), ct);
        metrics.Revoked(RegistryRevokeReasons.Operator, revoked);
        janitor.Nudge();
        await AuditAsync(audit, db, AuditTypes.RegistryRevokeAll, Ip(http), $"revoked={revoked}", ct);
        return Results.Ok(new { revoked });
    }

    private static async Task AuditAsync(AuditLog audit, AwidDbContext db, string type, string? ip, string? detail, CancellationToken ct)
    {
        audit.Record(type, userId: null, ip, detail);
        await db.SaveChangesAsync(ct);
    }
}
