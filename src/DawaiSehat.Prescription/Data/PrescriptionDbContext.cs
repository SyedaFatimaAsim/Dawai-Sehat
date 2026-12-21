using System.Text.RegularExpressions;
using DawaiSehat.Prescription.Domain;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Prescription.Data;

/// <summary>The Prescription service's own database (prescription_db). No other service reads it.</summary>
public class PrescriptionDbContext(DbContextOptions<PrescriptionDbContext> options) : DbContext(options)
{
    public DbSet<MedicineCatalogItem> MedicineCatalog => Set<MedicineCatalogItem>();
    public DbSet<PrescriptionDraft> Prescriptions => Set<PrescriptionDraft>();
    public DbSet<PrescriptionItem> PrescriptionItems => Set<PrescriptionItem>();
    public DbSet<ExtractionRun> ExtractionRuns => Set<ExtractionRun>();
    public DbSet<UploadCounter> UploadCounters => Set<UploadCounter>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // vector = embeddings (RAG), pg_trgm = fuzzy text search on medicine names.
        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.HasPostgresExtension("pg_trgm");

        modelBuilder.Entity<MedicineCatalogItem>(e =>
        {
            e.ToTable("medicine_catalog");
            e.HasKey(x => x.Id);
            e.Property(x => x.BrandName).HasMaxLength(200).IsRequired();
            e.Property(x => x.GenericName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Strength).HasMaxLength(50).IsRequired();
            e.Property(x => x.Form).HasMaxLength(50).IsRequired();
            e.Property(x => x.SearchText).HasMaxLength(CatalogCsv.MaxSearchTextLength).IsRequired();
            e.Property(x => x.EmbeddingModel).HasMaxLength(100);
            e.Property(x => x.Embedding).HasColumnType($"vector({EmbeddingDefaults.Dimensions})");

            // The same product is listed once.
            e.HasIndex(x => new { x.BrandName, x.GenericName, x.Strength, x.Form }).IsUnique().HasDatabaseName("ux_medicine_catalog_product");
            // Trigram index: fast "looks like" search that survives spelling mistakes. The vector index comes with the RAG task.
            e.HasIndex(x => x.SearchText).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_medicine_catalog_search_text_trgm");
        });

        modelBuilder.Entity<PrescriptionDraft>(e =>
        {
            e.ToTable("prescriptions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Image).IsRequired(); // bytea
            e.Property(x => x.ContentType).HasMaxLength(100).IsRequired();
            e.Property(x => x.FailureReason).HasMaxLength(100);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            // The database is the last wall: size within 1 byte to 5 MB, size_bytes tells the truth, status is a known value.
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_prescriptions_size_bytes", "size_bytes > 0 AND size_bytes <= 5242880");
                t.HasCheckConstraint("ck_prescriptions_size_matches_image", "size_bytes = octet_length(image)");
                t.HasCheckConstraint("ck_prescriptions_status", "status IN ('Draft', 'Ready', 'Confirmed', 'Failed')");
            });
            // The list screen asks "my prescriptions, newest first".
            e.HasIndex(x => new { x.CaregiverId, x.CreatedAt }).HasDatabaseName("ix_prescriptions_caregiver_id_created_at");
            e.HasMany(x => x.Items).WithOne().HasForeignKey(x => x.PrescriptionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PrescriptionItem>(e =>
        {
            e.ToTable("prescription_items");
            e.HasKey(x => x.Id);
            e.Property(x => x.ExtractedName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Strength).HasMaxLength(100);
            e.Property(x => x.Dose).HasMaxLength(100);
            e.Property(x => x.Times).HasMaxLength(100);
            e.Property(x => x.Duration).HasMaxLength(100);
            e.Property(x => x.FoodInstruction).HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
            // No match found in the catalog is normal; deleting a catalog row must not delete drafts.
            e.HasOne<MedicineCatalogItem>().WithMany().HasForeignKey(x => x.MatchedMedicineId).OnDelete(DeleteBehavior.SetNull);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_prescription_items_status", "status IN ('Pending', 'Accepted', 'Rejected', 'Added')");
                t.HasCheckConstraint("ck_prescription_items_confidence", "confidence IS NULL OR (confidence >= 0 AND confidence <= 1)");
            });
            e.HasIndex(x => new { x.PrescriptionId, x.Position }).IsUnique().HasDatabaseName("ux_prescription_items_position");
        });

        // Usage numbers only. No prescription text, so this table is safe to look at and to keep.
        modelBuilder.Entity<ExtractionRun>(e =>
        {
            e.ToTable("extraction_runs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Model).HasMaxLength(100).IsRequired();
            e.Property(x => x.ErrorType).HasMaxLength(100);
            e.HasOne<PrescriptionDraft>().WithMany().HasForeignKey(x => x.PrescriptionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.PrescriptionId).HasDatabaseName("ix_extraction_runs_prescription_id");
        });

        modelBuilder.Entity<UploadCounter>(e =>
        {
            e.ToTable("upload_counters");
            e.HasKey(x => new { x.CaregiverId, x.Day });
        });

        UseSnakeCaseColumns(modelBuilder);
    }

    // The architecture asks for snake_case column names (extracted_name, not ExtractedName).
    private static void UseSnakeCaseColumns(ModelBuilder modelBuilder)
    {
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
        {
            var snakeCase = Regex.Replace(property.Name, "(?<=[a-z0-9])(?=[A-Z])", "_").ToLowerInvariant();
            property.SetColumnName(snakeCase);
        }
    }
}
