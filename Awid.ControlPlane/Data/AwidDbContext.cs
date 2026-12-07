using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Awid.ControlPlane.Data;

public sealed class AwidDbContext(DbContextOptions<AwidDbContext> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<User> Users => Set<User>();

    public DbSet<UserSession> UserSessions => Set<UserSession>();

    public DbSet<AccessToken> AccessTokens => Set<AccessToken>();

    public DbSet<DeviceAuthorization> DeviceAuthorizations => Set<DeviceAuthorization>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<ReservedSubdomain> ReservedSubdomains => Set<ReservedSubdomain>();

    public DbSet<UsageDaily> UsageDaily => Set<UsageDaily>();

    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();

    public DbSet<EmailVerificationToken> EmailVerificationTokens => Set<EmailVerificationToken>();

    public DbSet<BetaEntitlement> BetaEntitlements => Set<BetaEntitlement>();

    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    public DbSet<Invoice> Invoices => Set<Invoice>();

    public DbSet<PolicyAcceptance> PolicyAcceptances => Set<PolicyAcceptance>();

    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<PaymentProviderEvent> PaymentProviderEvents => Set<PaymentProviderEvent>();

    public DbSet<AdminAuditEvent> AdminAuditEvents => Set<AdminAuditEvent>();

    public DbSet<PlatformSetting> PlatformSettings => Set<PlatformSetting>();

    public DbSet<RegistryCredential> RegistryCredentials => Set<RegistryCredential>();

    public DbSet<RegistrySettings> RegistrySettings => Set<RegistrySettings>();

    /// <summary>ASP.NET Core Data Protection keys, so auth cookies survive restarts and work across instances.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<User>(e =>
        {
            e.ToTable("users");
            e.Property(u => u.Email).HasMaxLength(254);
            e.HasIndex(u => u.Email).IsUnique();
            e.Property(u => u.PasswordHash).HasMaxLength(512);
            e.Property(u => u.DisplayName).HasMaxLength(100);
            e.Property(u => u.SuspensionReason).HasMaxLength(500);
            e.Property(u => u.BanReason).HasMaxLength(500);
        });

        model.Entity<UserSession>(e =>
        {
            e.ToTable("user_sessions");
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.UserId, s.ExpiresAt });
            e.Property(s => s.UserAgent).HasMaxLength(512);
            e.Property(s => s.IpAddress).HasMaxLength(64);
        });

        model.Entity<AccessToken>(e =>
        {
            e.ToTable("access_tokens");
            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(t => t.Name).HasMaxLength(100);
            e.Property(t => t.Prefix).HasMaxLength(32);
            e.HasIndex(t => t.Prefix).IsUnique();
            e.HasIndex(t => t.UserId);
            e.Property(t => t.SecretHash).HasMaxLength(32);
        });

        model.Entity<DeviceAuthorization>(e =>
        {
            e.ToTable("device_authorizations");
            e.HasIndex(d => d.DeviceCodeHash).IsUnique();
            e.HasIndex(d => d.UserCode).IsUnique();
            e.Property(d => d.UserCode).HasMaxLength(16);
            e.Property(d => d.ClientName).HasMaxLength(100);
            e.HasOne(d => d.ApprovedByUser).WithMany().HasForeignKey(d => d.ApprovedByUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(d => d.ExpiresAt);
        });

        model.Entity<Project>(e =>
        {
            e.ToTable("projects");
            e.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(p => p.Name).HasMaxLength(100);
            e.HasIndex(p => new { p.UserId, p.Name }).IsUnique();
        });

        model.Entity<ReservedSubdomain>(e =>
        {
            e.ToTable("reserved_subdomains");
            e.HasOne(r => r.Project).WithMany(p => p.Subdomains).HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(r => r.Subdomain).HasMaxLength(63);
            e.HasIndex(r => r.Subdomain).IsUnique();
        });

        model.Entity<UsageDaily>(e =>
        {
            e.ToTable("usage_daily");
            e.HasKey(u => new { u.UserId, u.Day, u.Subdomain });
            e.Property(u => u.Subdomain).HasMaxLength(63);
            e.HasOne<User>().WithMany().HasForeignKey(u => u.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(u => u.Day);
        });

        model.Entity<AuditEvent>(e =>
        {
            e.ToTable("audit_events");
            e.Property(a => a.Type).HasMaxLength(64);
            e.Property(a => a.IpAddress).HasMaxLength(64);
            e.Property(a => a.Detail).HasMaxLength(256);
            e.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(a => new { a.UserId, a.CreatedAt });
            e.HasIndex(a => a.CreatedAt);
        });

        model.Entity<PasswordResetToken>(e =>
        {
            e.ToTable("password_reset_tokens");
            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(t => t.TokenHash).HasMaxLength(32);
            // Fast token lookup by hash (also acts as a uniqueness constraint for the hash value itself).
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.ExpiresAt);
            // Partial unique index: at most one unconsumed token per user at a time.
            // Prevents concurrent duplicate creation; the application catches the resulting DbUpdateException.
            e.HasIndex(t => t.UserId).HasFilter("used_at IS NULL").IsUnique();
        });

        model.Entity<EmailVerificationToken>(e =>
        {
            e.ToTable("email_verification_tokens");
            e.HasOne(t => t.User).WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(t => t.TokenHash).HasMaxLength(32);
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.ExpiresAt);
            // Partial unique index: at most one unconsumed verification token per user at a time.
            e.HasIndex(t => t.UserId).HasFilter("used_at IS NULL").IsUnique();
        });

        model.Entity<DataProtectionKey>().ToTable("data_protection_keys");

        model.Entity<BetaEntitlement>(e =>
        {
            e.ToTable("beta_entitlements");
            e.HasOne(b => b.User).WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(b => b.Product).HasMaxLength(32);
            e.Property(b => b.GrantedBy).HasMaxLength(256);
            // One active grant per user per product at a time.
            e.HasIndex(b => new { b.UserId, b.Product }).HasFilter("revoked_at IS NULL").IsUnique();
        });

        model.Entity<Subscription>(e =>
        {
            e.ToTable("subscriptions");
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(s => s.Product).HasMaxLength(32);
            e.Property(s => s.Plan).HasMaxLength(32);
            e.Property(s => s.ExternalRef).HasMaxLength(256);
            e.Property(s => s.Status).HasMaxLength(16).HasDefaultValue(SubscriptionStatuses.Active);
            e.Property(s => s.Source).HasMaxLength(16).HasDefaultValue(SubscriptionSources.Admin);
            e.Property(s => s.Provider).HasMaxLength(32);
            e.Property(s => s.ProviderSubscriptionRef).HasMaxLength(128);
            e.Property(s => s.Currency).HasMaxLength(3).HasDefaultValue("USD");   // the charged currency (see PlanCatalog.ChargeCurrency); MAD is never charged
            e.Property(s => s.ScheduledPlan).HasMaxLength(32);
            e.Property(s => s.ProviderCustomerRef).HasMaxLength(128);
            e.Property(s => s.StatusReason).HasMaxLength(32);
            // Index for fast active-subscription lookup by user.
            e.HasIndex(s => new { s.UserId, s.Product, s.EndsAt });
            e.HasIndex(s => new { s.Provider, s.ProviderSubscriptionRef }).IsUnique().HasFilter("provider_subscription_ref IS NOT NULL");
        });

        model.Entity<Invoice>(e =>
        {
            e.ToTable("invoices");
            e.HasOne(i => i.User).WithMany().HasForeignKey(i => i.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Subscription>().WithMany().HasForeignKey(i => i.SubscriptionId).OnDelete(DeleteBehavior.SetNull);
            e.Property(i => i.Number).HasMaxLength(32);
            e.HasIndex(i => i.Number).IsUnique();
            e.Property(i => i.Status).HasMaxLength(16);
            e.Property(i => i.Plan).HasMaxLength(32);
            e.Property(i => i.Currency).HasMaxLength(3);
            e.Property(i => i.Provider).HasMaxLength(32);
            e.Property(i => i.ProviderRef).HasMaxLength(128);
            e.HasIndex(i => new { i.UserId, i.CreatedAt });
        });

        model.Entity<PolicyAcceptance>(e =>
        {
            e.ToTable("policy_acceptances");
            e.HasOne(a => a.User).WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Subscription>().WithMany().HasForeignKey(a => a.SubscriptionId).OnDelete(DeleteBehavior.SetNull);
            e.Property(a => a.PolicyVersion).HasMaxLength(32);
            e.Property(a => a.Documents).HasMaxLength(64);
            e.Property(a => a.Action).HasMaxLength(16);
            e.Property(a => a.Plan).HasMaxLength(32);
            e.HasIndex(a => new { a.UserId, a.AcceptedAt });
        });

        model.Entity<Payment>(e =>
        {
            e.ToTable("payments");
            e.HasOne(p => p.User).WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Invoice>().WithMany().HasForeignKey(p => p.InvoiceId).OnDelete(DeleteBehavior.SetNull);
            e.Property(p => p.Provider).HasMaxLength(32);
            e.Property(p => p.ProviderRef).HasMaxLength(128);
            e.HasIndex(p => new { p.Provider, p.ProviderRef }).IsUnique();
            e.Property(p => p.Status).HasMaxLength(16);
            e.Property(p => p.Currency).HasMaxLength(3);
            e.Property(p => p.FailureReason).HasMaxLength(256);
            e.HasIndex(p => new { p.UserId, p.CreatedAt });
        });

        model.Entity<PaymentProviderEvent>(e =>
        {
            e.ToTable("payment_provider_events");
            e.Property(p => p.Id).UseIdentityAlwaysColumn();
            e.Property(p => p.Provider).HasMaxLength(32);
            e.Property(p => p.EventId).HasMaxLength(128);
            e.HasIndex(p => new { p.Provider, p.EventId }).IsUnique();   // an event delivered twice is processed once
            e.Property(p => p.EventType).HasMaxLength(64);
            e.Property(p => p.Outcome).HasMaxLength(16);
            e.Property(p => p.Detail).HasMaxLength(1024);
            e.Property(p => p.ProviderSubscriptionRef).HasMaxLength(128);
            e.Property(p => p.ProviderTransactionRef).HasMaxLength(128);
            e.Property(p => p.Currency).HasMaxLength(3);
            e.Property(p => p.ResolvedBy).HasMaxLength(320);
            e.HasIndex(p => new { p.Outcome, p.ResolvedAt });
            e.HasIndex(p => p.SubscriptionId);
            e.HasIndex(p => p.ReceivedAt);
        });

        model.Entity<AdminAuditEvent>(e =>
        {
            e.ToTable("admin_audit_events");
            e.Property(a => a.AdminEmail).HasMaxLength(254);
            e.Property(a => a.Action).HasMaxLength(64);
            e.Property(a => a.TargetType).HasMaxLength(32);
            e.Property(a => a.TargetId).HasMaxLength(64);
            e.Property(a => a.Changes).HasMaxLength(1024);
            e.Property(a => a.Reason).HasMaxLength(500);
            e.Property(a => a.Outcome).HasMaxLength(16);
            e.Property(a => a.IpAddress).HasMaxLength(64);
            e.HasIndex(a => a.CreatedAt);
            e.HasIndex(a => new { a.TargetType, a.TargetId });
            e.HasIndex(a => a.AdminUserId);
        });

        model.Entity<PlatformSetting>(e =>
        {
            e.ToTable("platform_settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(64);
            e.Property(x => x.Value).HasMaxLength(256);
        });
        model.Entity<RegistryCredential>(e =>
        {
            e.ToTable("registry_credentials");
            // RESTRICT: a user with credential rows still in Azure cannot be deleted from under the janitor, which needs the names.
            e.HasOne(c => c.User).WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Restrict);
            e.Property(c => c.State).HasMaxLength(16);
            e.Property(c => c.TokenName).HasMaxLength(50);
            e.Property(c => c.ScopeMapName).HasMaxLength(50);
            e.Property(c => c.PasswordName).HasMaxLength(32);
            e.Property(c => c.RepositoryPrefix).HasMaxLength(64);
            e.Property(c => c.RevokeReason).HasMaxLength(16);
            e.Property(c => c.LastError).HasMaxLength(512);
            e.HasIndex(c => c.TokenName).IsUnique();
            e.HasIndex(c => c.ScopeMapName).IsUnique();
            // THE "one open credential per user" guarantee, enforced by the database: concurrent issuances cannot both insert.
            e.HasIndex(c => c.UserId).HasFilter("state IN ('pending', 'active')").IsUnique().HasDatabaseName("ux_registry_credentials_user_open");
            e.HasIndex(c => new { c.UserId, c.RequestedAt });
            // The janitor's two scans.
            e.HasIndex(c => c.NextAttemptAt).HasFilter("state = 'revoking'").HasDatabaseName("ix_registry_credentials_revoking_next_attempt");
            e.HasIndex(c => c.ExpiresAt).HasFilter("state = 'active'").HasDatabaseName("ix_registry_credentials_active_expires");
            e.ToTable(t => t.HasCheckConstraint("ck_registry_credentials_state", "state IN ('pending', 'active', 'revoking', 'closed')"));
        });

        model.Entity<RegistrySettings>(e =>
        {
            e.ToTable("registry_settings");
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.Note).HasMaxLength(256);
            e.ToTable(t => t.HasCheckConstraint("ck_registry_settings_singleton", "id = 1"));
        });
    }
}
