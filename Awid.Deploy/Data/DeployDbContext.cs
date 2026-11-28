using Microsoft.EntityFrameworkCore;

namespace Awid.Deploy.Data;

public sealed class DeployDbContext(DbContextOptions<DeployDbContext> options) : DbContext(options)
{
    public DbSet<Deployment> Deployments => Set<Deployment>();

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

            // Index for per-user queries (list, count-for-limit)
            e.HasIndex(d => new { d.UserId, d.StoppedAt });

            // A user cannot have two ACTIVE deployments with one name (the name is the address). A deleted deployment (StoppedAt set) frees its name at once. The same
            // rule is checked under the per-user lock in TryCreateAsync; this index is what holds for every other writer.
            e.HasIndex(d => new { d.UserId, d.Name })
                .IsUnique()
                .HasFilter("stopped_at IS NULL")
                .HasDatabaseName("ux_deployments_user_name_active");
        });
    }
}
