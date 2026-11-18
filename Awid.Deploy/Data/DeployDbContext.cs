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
        });
    }
}
