using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DawaiSehat.Care.Data;

/// <summary>
/// Used only by the `dotnet ef migrations add` tool, which needs a DbContext but never connects to a database.
/// The app itself reads the real connection string from configuration (see Program.cs).
/// </summary>
public class CareDbContextFactory : IDesignTimeDbContextFactory<CareDbContext>
{
    public CareDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CareDbContext>()
            .UseNpgsql("Host=localhost;Database=care_db_design_time")
            .Options);
}
