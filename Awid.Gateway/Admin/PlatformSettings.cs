using Awid.ControlPlane.Data;
using Microsoft.EntityFrameworkCore;

namespace Awid.Gateway.Admin;

/// <summary>A switch an administrator can change at runtime, with its default (what holds while nobody has set it).</summary>
public sealed record PlatformSettingDefinition(string Key, string Kind, string Default, string Label, string Description);

/// <summary>
/// The platform switches administrators control from the administration dashboard. Stored in <c>platform_settings</c>; a key nobody has set has its default. Only the keys
/// listed here exist (anything else is refused), and none of them can turn on something that is off in the deployment's configuration: registry issuance and BYOR are not here,
/// and the free plan's switch only ADDS to <c>Gateway:DeployFreePreview:Enabled</c> (either one opens it; both default to off).
/// </summary>
public sealed class PlatformSettings(AwidDbContext db, TimeProvider clock)
{
    public const string RegistrationsOpen = "registrations.open";
    public const string DeployCreationOpen = "deploy.creation.open";
    public const string FreePlanOpen = "deploy.free_plan.open";
    public const string Announcement = "announcement";

    public static string PlanAvailable(string planId) => $"plans.{planId}.available";

    public static readonly IReadOnlyList<PlatformSettingDefinition> Definitions =
    [
        new(RegistrationsOpen, "bool", "true", "New registrations", "When off, nobody can create a new account (existing accounts are not affected)."),
        new(DeployCreationOpen, "bool", "true", "New deployments", "When off, no new deployment can be created (existing ones keep running and can be updated, stopped and started)."),
        new(FreePlanOpen, "bool", "false", "Free plan for every verified account",
            "When on, every verified account without another plan gets the Free plan's limits. Off by default: then only accounts an administrator gave a plan (or beta access) can deploy."),
        // Paid plans are NOT offered by default: one can be turned on only once the Runtime's configured capacity holds one account at that plan's limits (CapacityGuard).
        .. Awid.Gateway.ControlPlane.PlanCatalog.All.Select(p => new PlatformSettingDefinition(PlanAvailable(p.Id), "bool", p.Paid ? "false" : "true", $"{p.Name} plan offered",
            $"When off, the {p.Name} plan is shown as \"coming soon\" on the pricing page and cannot be chosen (users who have it keep it). It can be turned on only when the Runtime's configured capacity holds one account at its limits.")),
        new(Announcement, "text", "", "Announcement", "A short message shown at the top of every user's dashboard (maintenance, incidents). Empty: none."),
    ];

    public static PlatformSettingDefinition? Definition(string key) => Definitions.FirstOrDefault(d => d.Key == key);

    /// <summary>Every known setting with its current value (the default when unset).</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct)
    {
        var stored = await db.PlatformSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        return Definitions.ToDictionary(d => d.Key, d => stored.TryGetValue(d.Key, out var v) ? v : d.Default);
    }

    public async Task<bool> GetBoolAsync(string key, CancellationToken ct)
    {
        var definition = Definition(key) ?? throw new ArgumentException($"Unknown setting {key}", nameof(key));
        var value = await db.PlatformSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct) ?? definition.Default;
        return value == "true";
    }

    public async Task<string> GetTextAsync(string key, CancellationToken ct)
    {
        var definition = Definition(key) ?? throw new ArgumentException($"Unknown setting {key}", nameof(key));
        return await db.PlatformSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct) ?? definition.Default;
    }

    /// <summary>Null when the value is acceptable for the key; otherwise why not.</summary>
    public static string? Problem(string key, string? value)
    {
        var definition = Definition(key);
        if (definition is null) return "Unknown setting.";
        if (value is null) return "A value is required.";
        if (definition.Kind == "bool" && value is not ("true" or "false")) return "The value must be true or false.";
        if (definition.Kind == "text" && (value.Length > 256 || value.Any(char.IsControl))) return "At most 256 characters, without control characters.";
        return null;
    }

    /// <summary>Stages the change in the current unit of work (the caller saves it together with the audit record). Returns the previous value.</summary>
    public async Task<string> StageAsync(string key, string value, Guid adminId, CancellationToken ct)
    {
        var definition = Definition(key) ?? throw new ArgumentException($"Unknown setting {key}", nameof(key));
        var row = await db.PlatformSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
        var previous = row?.Value ?? definition.Default;
        if (row is null) db.PlatformSettings.Add(new PlatformSetting { Key = key, Value = value, UpdatedAt = clock.GetUtcNow(), UpdatedBy = adminId });
        else { row.Value = value; row.UpdatedAt = clock.GetUtcNow(); row.UpdatedBy = adminId; }
        return previous;
    }
}
