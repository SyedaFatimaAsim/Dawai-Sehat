using System.Text.RegularExpressions;
using DawaiSehat.Care.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Data;

/// <summary>
/// The Care service's own database (care_db). IdentityUserContext adds the Identity tables for users, without
/// roles: a caregiver is the only kind of user. No other service reads this database.
/// </summary>
public class CareDbContext(DbContextOptions<CareDbContext> options)
    : IdentityUserContext<Caregiver, Guid>(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // Identity first, then we rename and tighten

        modelBuilder.Entity<Caregiver>(e =>
        {
            e.ToTable("caregivers");
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.WhatsappNumber).HasMaxLength(16).IsRequired();

            // Identity's own email index is NOT unique. Make it unique: the second wall behind the
            // duplicate-email check (two signups at the same moment cannot both succeed).
            e.HasIndex(x => x.NormalizedEmail).IsUnique().HasDatabaseName("ux_caregivers_normalized_email");
        });
        modelBuilder.Entity<IdentityUserClaim<Guid>>().ToTable("caregiver_claims");
        modelBuilder.Entity<IdentityUserLogin<Guid>>().ToTable("caregiver_logins");
        modelBuilder.Entity<IdentityUserToken<Guid>>().ToTable("caregiver_tokens");

        UseSnakeCaseColumns(modelBuilder);
    }

    // Identity names columns like "NormalizedEmail"; the architecture asks for snake_case (normalized_email).
    private static void UseSnakeCaseColumns(ModelBuilder modelBuilder)
    {
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
        {
            var snakeCase = Regex.Replace(property.Name, "(?<=[a-z0-9])(?=[A-Z])", "_").ToLowerInvariant();
            property.SetColumnName(snakeCase);
        }
    }
}
