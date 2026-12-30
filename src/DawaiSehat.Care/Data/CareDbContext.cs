using System.Text.RegularExpressions;
using DawaiSehat.Care.Data.Outbox;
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
    public DbSet<Patient> Patients => Set<Patient>();
    public DbSet<Medication> Medications => Set<Medication>();
    public DbSet<MedicationSchedule> MedicationSchedules => Set<MedicationSchedule>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<CaregiverAlert> CaregiverAlerts => Set<CaregiverAlert>();
    public DbSet<ProcessedEvent> ProcessedEvents => Set<ProcessedEvent>();
    public DbSet<DoseStatusEntry> DoseStatuses => Set<DoseStatusEntry>();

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
        modelBuilder.Entity<Patient>(e =>
        {
            e.ToTable("patients");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.WhatsappNumber).HasMaxLength(16).IsRequired();
            e.Property(x => x.Language).HasMaxLength(2).IsRequired();
            e.Property(x => x.TimeZone).HasMaxLength(64).IsRequired();

            // Restrict: deleting a caregiver must never silently delete the patients (health data).
            e.HasOne<Caregiver>().WithMany().HasForeignKey(x => x.CaregiverId).OnDelete(DeleteBehavior.Restrict);

            // One WhatsApp number belongs to one patient, across all caregivers. The database enforces it,
            // so two requests at the same moment cannot both succeed.
            e.HasIndex(x => x.WhatsappNumber).IsUnique().HasDatabaseName("ux_patients_whatsapp_number");
            // Every list and lookup filters by caregiver.
            e.HasIndex(x => x.CaregiverId).HasDatabaseName("ix_patients_caregiver_id");
        });
        modelBuilder.Entity<Medication>(e =>
        {
            // CHECK constraints: the API validates too, but the database is the last wall against bad rows
            // (a future code path, a manual fix). Column names are the snake_case ones.
            e.ToTable("medications", t =>
            {
                t.HasCheckConstraint("ck_medications_instructions",
                    $"instructions IN ('{FoodInstruction.BeforeFood}', '{FoodInstruction.AfterFood}', '{FoodInstruction.AnyTime}')");
                t.HasCheckConstraint("ck_medications_dose_quantity",
                    $"dose_quantity > 0 AND dose_quantity <= {Medication.MaxDoseQuantity}");
                t.HasCheckConstraint("ck_medications_end_date", "end_date IS NULL OR end_date >= start_date");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Strength).HasMaxLength(50);
            e.Property(x => x.DoseQuantity).HasColumnType("numeric(5,2)");
            e.Property(x => x.Instructions).HasMaxLength(20).IsRequired();
            e.Property(x => x.StartDate).HasColumnType("date");

            // Restrict: removing a patient must never silently remove their medicines (health data).
            e.HasOne<Patient>().WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
            // Cascade: a schedule means nothing without its medicine, so deleting a medicine deletes its times.
            e.HasMany(x => x.Schedules).WithOne().HasForeignKey(x => x.MedicationId).OnDelete(DeleteBehavior.Cascade);

            // Every list and ownership lookup filters by patient.
            e.HasIndex(x => x.PatientId).HasDatabaseName("ix_medications_patient_id");
        });
        modelBuilder.Entity<MedicationSchedule>(e =>
        {
            e.ToTable("medication_schedules", t =>
                t.HasCheckConstraint("ck_medication_schedules_days_of_week", "cardinality(days_of_week) BETWEEN 1 AND 7"));
            e.HasKey(x => x.Id);
            e.Property(x => x.TimeOfDay).HasColumnType("time");
            e.Property(x => x.DaysOfWeek).HasColumnType("smallint[]");

            // The same time twice for one medicine would send two reminders at once.
            e.HasIndex(x => new { x.MedicationId, x.TimeOfDay }).IsUnique()
                .HasDatabaseName("ux_medication_schedules_medication_time");
        });
        modelBuilder.Entity<OutboxMessage>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasKey(x => x.Id);
            e.Property(x => x.Topic).HasMaxLength(100).IsRequired();
            e.Property(x => x.Key).HasMaxLength(100).IsRequired();
            e.Property(x => x.Type).HasMaxLength(100).IsRequired();
            e.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();

            // The publisher only looks for unsent rows, oldest first. A partial index keeps it small: sent rows are not in it.
            e.HasIndex(x => x.CreatedAt).HasFilter("sent_at IS NULL").HasDatabaseName("ix_outbox_messages_unsent");
            // The retention job deletes sent rows by sent_at. The mirror image of the index above: only sent rows are in it.
            e.HasIndex(x => x.SentAt).HasFilter("sent_at IS NOT NULL").HasDatabaseName("ix_outbox_messages_sent");
        });
        modelBuilder.Entity<CaregiverAlert>(e =>
        {
            e.ToTable("caregiver_alerts", t =>
                t.HasCheckConstraint("ck_caregiver_alerts_type", $"type IN ('{AlertType.Missed}', '{AlertType.Unwell}')"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasMaxLength(10).IsRequired();
            e.Property(x => x.Medicines).HasMaxLength(CaregiverAlert.MaxMedicinesLength);
            e.Property(x => x.WhatsappAttempts).HasDefaultValue(0);

            // Restrict: alerts are health information, never deleted silently with a caregiver or patient.
            e.HasOne<Caregiver>().WithMany().HasForeignKey(x => x.CaregiverId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Patient>().WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);

            // One Kafka event never makes two alerts, even if the processed_events check were ever bypassed.
            e.HasIndex(x => x.SourceEventId).IsUnique().HasDatabaseName("ux_caregiver_alerts_source_event_id");
            // The dashboard list: one caregiver's alerts, newest first.
            e.HasIndex(x => new { x.CaregiverId, x.CreatedAt }).IsDescending(false, true)
                .HasDatabaseName("ix_caregiver_alerts_caregiver_created");
            // The WhatsApp retry job only looks for alerts that are not sent yet. A partial index keeps it small.
            e.HasIndex(x => x.CreatedAt).HasFilter("whatsapp_sent_at IS NULL").HasDatabaseName("ix_caregiver_alerts_unsent");
            // The patient foreign key (PostgreSQL does not index it by itself).
            e.HasIndex(x => x.PatientId).HasDatabaseName("ix_caregiver_alerts_patient_id");
            // The retention job deletes old alerts by created_at, across all caregivers. A second index on the same column needs this named overload.
            e.HasIndex(x => x.CreatedAt, "ix_caregiver_alerts_created_at").HasDatabaseName("ix_caregiver_alerts_created_at");
        });
        modelBuilder.Entity<DoseStatusEntry>(e =>
        {
            e.ToTable("dose_status", t =>
                t.HasCheckConstraint("ck_dose_status_status", $"status IN ('{DoseOutcome.Taken}', '{DoseOutcome.Missed}')"));
            // One row per dose. The "today" screen reads one patient's doses of one day, so patient first, then time.
            e.HasKey(x => new { x.PatientId, x.ScheduledAt });
            // The retention job deletes old doses by time across all patients (the key above starts with the patient).
            e.HasIndex(x => x.ScheduledAt).HasDatabaseName("ix_dose_status_scheduled_at");
            e.Property(x => x.Status).HasMaxLength(10).IsRequired();

            // Restrict: dose history is health information, never deleted silently with a patient.
            e.HasOne<Patient>().WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<ProcessedEvent>(e =>
        {
            e.ToTable("processed_events");
            e.HasKey(x => x.EventId);
            // The retention job deletes old ids by processed_at.
            e.HasIndex(x => x.ProcessedAt).HasDatabaseName("ix_processed_events_processed_at");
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
