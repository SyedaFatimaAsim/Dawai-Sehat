using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace DawaiSehat.Prescription.Data;

/// <summary>
/// Used only by the `dotnet ef migrations add` tool, which needs a DbContext but never connects to a database.
/// The app itself reads the real connection string from configuration (see Program.cs).
/// </summary>
public class PrescriptionDbContextFactory : IDesignTimeDbContextFactory<PrescriptionDbContext>
{
    public PrescriptionDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PrescriptionDbContext>()
            .UseNpgsql("Host=localhost;Database=prescription_db_design_time", npgsql => npgsql.UseVector())
            .Options);
}
