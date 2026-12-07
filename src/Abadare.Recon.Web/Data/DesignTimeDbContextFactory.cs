using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Abadare.Recon.Web.Data;

/// <summary>
/// Used only by "dotnet ef" when it creates migrations: migrations are always generated for SQL Server (the server
/// database). A developer PC runs on SQLite with EnsureCreated, which needs no migrations. Without this factory
/// "dotnet ef" starts the app in Development and generates SQLite migrations, which break on SQL Server.
/// The connection string is never opened when adding a migration.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ReconDbContext>
{
    public ReconDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ReconDbContext>()
            .UseSqlServer(@"Server=localhost\SQLEXPRESS;Database=AbadareRecon_Design;Trusted_Connection=True;TrustServerCertificate=True")
            .Options);
}
