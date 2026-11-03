using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Awid.ControlPlane.Data;

/// <summary>
/// Used only by <c>dotnet ef</c>. Generating a migration needs no database; applying one reads
/// <c>ConnectionStrings__Awid</c> (or the older <c>ConnectionStrings__MyTunnel</c>) from the environment.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AwidDbContext>
{
    public AwidDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Awid")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__MyTunnel")
            ?? "Host=localhost;Database=mytunnel;Username=mytunnel";
        return new AwidDbContext(new DbContextOptionsBuilder<AwidDbContext>()
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .Options);
    }
}
