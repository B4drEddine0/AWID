using Microsoft.EntityFrameworkCore;

namespace Awid.Deploy.Data;

public sealed class DeployDbContext(DbContextOptions<DeployDbContext> options) : DbContext(options)
{
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<DeploymentEvent> DeploymentEvents => Set<DeploymentEvent>();
    public DbSet<CustomDomain> CustomDomains => Set<CustomDomain>();
    public DbSet<ImageBuild> ImageBuilds => Set<ImageBuild>();
    public DbSet<SavedSource> SavedSources => Set<SavedSource>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Deployment>(e =>
        {
            e.ToTable("deployments");
            e.HasKey(d => d.DeploymentId);
            e.Property(d => d.DeploymentId).HasMaxLength(64);
            e.Property(d => d.Name).HasMaxLength(63);
            e.Property(d => d.ImageRef).HasMaxLength(1024);
            e.Property(d => d.PublicUrl).HasMaxLength(512);
            e.Property(d => d.Status).HasMaxLength(32);
            e.Property(d => d.HealthCheckPath).HasMaxLength(256);
            e.Property(d => d.LastError).HasMaxLength(2048);
            e.Property(d => d.StoppedBy).HasMaxLength(16);
            e.Property(d => d.Subdomain).HasMaxLength(63);
            e.Property(d => d.PreviousSubdomain).HasMaxLength(63);
            e.Ignore(d => d.CurrentSubdomain);

            // Two deployments can never be moved to one subdomain. (Conflicts with names and with subdomains still held are checked under one lock: AddressStore.)
            e.HasIndex(d => d.Subdomain).IsUnique().HasFilter("stopped_at IS NULL AND subdomain IS NOT NULL").HasDatabaseName("ux_deployments_subdomain_active");

            // Index for per-user queries (list, count-for-limit)
            e.HasIndex(d => new { d.UserId, d.StoppedAt });

            // A user cannot have two ACTIVE deployments with one name (the name is the address). A deleted deployment (StoppedAt set) frees its name at once. The same
            // rule is checked under the per-user lock in TryCreateAsync; this index is what holds for every other writer.
            e.HasIndex(d => new { d.UserId, d.Name })
                .IsUnique()
                .HasFilter("stopped_at IS NULL")
                .HasDatabaseName("ux_deployments_user_name_active");
        });

        model.Entity<DeploymentEvent>(e =>
        {
            e.ToTable("deployment_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.DeploymentId).HasMaxLength(64);
            e.Property(x => x.DeploymentName).HasMaxLength(63);
            e.Property(x => x.Type).HasMaxLength(32);
            e.Property(x => x.Actor).HasMaxLength(16);
            e.Property(x => x.Message).HasMaxLength(1024);
            e.HasIndex(x => new { x.DeploymentId, x.Id });
            e.HasIndex(x => new { x.UserId, x.Id });
            e.HasIndex(x => x.CreatedAt);
        });

        model.Entity<ImageBuild>(e =>
        {
            e.ToTable("image_builds");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(32);
            e.Property(x => x.DeploymentId).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.BaseImageRef).HasMaxLength(1024);
            e.Property(x => x.ImageRef).HasMaxLength(1024);
            e.Property(x => x.Error).HasMaxLength(2048);
            e.HasIndex(x => new { x.DeploymentId, x.CreatedAt });
            e.HasIndex(x => x.Status);
            // One build of a deployment waits or runs at a time: a newer change replaces it (one that is being deployed is finished first).
            e.HasIndex(x => x.DeploymentId).IsUnique().HasFilter("status IN ('queued', 'building')").HasDatabaseName("ux_image_builds_open");
        });

        model.Entity<SavedSource>(e =>
        {
            e.ToTable("saved_sources");
            e.HasKey(x => x.DeploymentId);
            e.Property(x => x.DeploymentId).HasMaxLength(64);
            e.Property(x => x.ImageRef).HasMaxLength(1024);
            e.Property(x => x.FileName).HasMaxLength(64);
        });

        model.Entity<CustomDomain>(e =>
        {
            e.ToTable("custom_domains");
            e.HasKey(x => x.Id);
            e.Property(x => x.DeploymentId).HasMaxLength(64);
            e.Property(x => x.Hostname).HasMaxLength(253);
            e.Property(x => x.VerificationToken).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(32);
            e.Property(x => x.RemovedReason).HasMaxLength(256);
            e.Property(x => x.LastError).HasMaxLength(1024);
            e.Property(x => x.CertificateStatus).HasMaxLength(16);
            e.Property(x => x.CertificateDetail).HasMaxLength(512);
            e.Property(x => x.Suspension).HasMaxLength(32);

            // ONE verified owner per name at a time, whoever it is: the guarantee against two tenants serving the same name (TryMarkVerifiedAsync checks it too).
            e.HasIndex(x => x.Hostname).IsUnique().HasFilter("removed_at IS NULL AND verified_at IS NOT NULL").HasDatabaseName("ux_custom_domains_verified_hostname");
            // One open claim per user per name.
            e.HasIndex(x => new { x.UserId, x.Hostname }).IsUnique().HasFilter("removed_at IS NULL").HasDatabaseName("ux_custom_domains_user_hostname_open");
            e.HasIndex(x => new { x.DeploymentId, x.RemovedAt });
        });
    }
}
