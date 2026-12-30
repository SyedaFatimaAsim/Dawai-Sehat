using DawaiSehat.Reminder.Data.Outbox;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Reminder.Data;

/// <summary>The Reminder service's own database (reminder_db). No other service reads it.</summary>
public class ReminderDbContext(DbContextOptions<ReminderDbContext> options) : DbContext(options)
{
    public DbSet<InboundMessageRow> InboundMessages => Set<InboundMessageRow>();

    public DbSet<PatientRow> Patients => Set<PatientRow>();
    public DbSet<PatientScheduleRow> PatientSchedules => Set<PatientScheduleRow>();
    public DbSet<ScheduleVersionRow> ScheduleVersions => Set<ScheduleVersionRow>();
    public DbSet<ProcessedEventRow> ProcessedEvents => Set<ProcessedEventRow>();
    public DbSet<DoseEventRow> DoseEvents => Set<DoseEventRow>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureSyncTables(modelBuilder);
        ConfigureDoseEvents(modelBuilder);
        ConfigureOutbox(modelBuilder);

        // snake_case names, as the architecture asks. Written out by hand: the table is small.
        modelBuilder.Entity<InboundMessageRow>(e =>
        {
            e.ToTable("inbound_messages");
            e.HasKey(x => x.Id);

            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.WhatsappMessageId).HasColumnName("whatsapp_message_id").HasMaxLength(200).IsRequired();
            e.Property(x => x.FromNumber).HasColumnName("from_number").HasMaxLength(32).IsRequired();
            e.Property(x => x.Type).HasColumnName("type").HasMaxLength(16).IsRequired();
            e.Property(x => x.Body).HasColumnName("body");
            e.Property(x => x.MediaId).HasColumnName("media_id").HasMaxLength(200);
            e.Property(x => x.SentAt).HasColumnName("sent_at");
            e.Property(x => x.ReceivedAt).HasColumnName("received_at");
            e.Property(x => x.HandledAt).HasColumnName("handled_at");
            e.Property(x => x.HandleAttempts).HasColumnName("handle_attempts").HasDefaultValue(0);
            e.Property(x => x.LastAttemptAt).HasColumnName("last_attempt_at");

            // The second wall against duplicate webhook deliveries (architecture.md section 7).
            e.HasIndex(x => x.WhatsappMessageId).IsUnique().HasDatabaseName("ux_inbound_messages_whatsapp_message_id");
            // The retention job deletes old messages by received_at.
            e.HasIndex(x => x.ReceivedAt).HasDatabaseName("ix_inbound_messages_received_at");
            // The reply retry sweeper looks only at messages not handled yet: a small index (two columns, so it is not the same index as the one above), almost empty in normal times.
            e.HasIndex(x => new { x.ReceivedAt, x.HandleAttempts }).HasFilter("handled_at IS NULL").HasDatabaseName("ix_inbound_messages_unhandled");
        });
    }

    private static void ConfigureSyncTables(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PatientRow>(e =>
        {
            e.ToTable("patients");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(FieldLimits.PatientName).IsRequired();
            e.Property(x => x.WhatsappNumber).HasColumnName("whatsapp_number").HasMaxLength(FieldLimits.WhatsappNumber).IsRequired();
            e.Property(x => x.Language).HasColumnName("language").HasMaxLength(FieldLimits.Language).IsRequired();
            e.Property(x => x.TimeZone).HasColumnName("time_zone").HasMaxLength(FieldLimits.TimeZone).IsRequired();
            e.Property(x => x.IsActive).HasColumnName("is_active");
            e.Property(x => x.OptedOutAt).HasColumnName("opted_out_at");
            e.Property(x => x.WelcomedAt).HasColumnName("welcomed_at");
            e.Property(x => x.WelcomeAttempts).HasColumnName("welcome_attempts").HasDefaultValue(0);
            e.Property(x => x.AppliedAt).HasColumnName("applied_at");
        });

        modelBuilder.Entity<PatientScheduleRow>(e =>
        {
            e.ToTable("patient_schedules");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.MedicationId).HasColumnName("medication_id");
            e.Property(x => x.MedicationName).HasColumnName("medication_name").HasMaxLength(FieldLimits.MedicationName).IsRequired();
            e.Property(x => x.Strength).HasColumnName("strength").HasMaxLength(FieldLimits.Strength);
            e.Property(x => x.DoseQuantity).HasColumnName("dose_quantity");
            e.Property(x => x.Instructions).HasColumnName("instructions").HasMaxLength(FieldLimits.Instructions).IsRequired();
            e.Property(x => x.StartDate).HasColumnName("start_date");
            e.Property(x => x.EndDate).HasColumnName("end_date");
            e.Property(x => x.TimeOfDay).HasColumnName("time_of_day");
            e.Property(x => x.DaysOfWeek).HasColumnName("days_of_week").HasColumnType("smallint[]");

            // The handler always works per patient (delete the old rows, insert the new ones), and so will the scheduler.
            e.HasIndex(x => x.PatientId).HasDatabaseName("ix_patient_schedules_patient_id");
        });

        modelBuilder.Entity<ScheduleVersionRow>(e =>
        {
            e.ToTable("schedule_versions");
            e.HasKey(x => x.PatientId);
            e.Property(x => x.PatientId).HasColumnName("patient_id").ValueGeneratedNever();
            e.Property(x => x.AppliedAt).HasColumnName("applied_at");
        });

        modelBuilder.Entity<ProcessedEventRow>(e =>
        {
            e.ToTable("processed_events");
            e.HasKey(x => x.EventId);
            e.Property(x => x.EventId).HasColumnName("event_id").ValueGeneratedNever();
            e.Property(x => x.ProcessedAt).HasColumnName("processed_at");
            // The retention job deletes old ids by processed_at.
            e.HasIndex(x => x.ProcessedAt).HasDatabaseName("ix_processed_events_processed_at");
        });
    }

    // Same table shape as Care's outbox (copied on purpose: services share no code except Contracts).
    private static void ConfigureOutbox(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OutboxMessage>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Topic).HasColumnName("topic").HasMaxLength(100).IsRequired();
            e.Property(x => x.Key).HasColumnName("key").HasMaxLength(100).IsRequired();
            e.Property(x => x.Type).HasColumnName("type").HasMaxLength(100).IsRequired();
            e.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.SentAt).HasColumnName("sent_at");
            e.Property(x => x.Attempts).HasColumnName("attempts");

            // The publisher only looks for unsent rows, oldest first. A partial index keeps it small: sent rows are not in it.
            e.HasIndex(x => x.CreatedAt).HasFilter("sent_at IS NULL").HasDatabaseName("ix_outbox_messages_unsent");
            // The retention job deletes sent rows by sent_at. The mirror image of the index above: only sent rows are in it.
            e.HasIndex(x => x.SentAt).HasFilter("sent_at IS NOT NULL").HasDatabaseName("ix_outbox_messages_sent");
        });
    }

    private static void ConfigureDoseEvents(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DoseEventRow>(e =>
        {
            e.ToTable("dose_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.ScheduledAt).HasColumnName("scheduled_at");
            e.Property(x => x.Medicines).HasColumnName("medicines").IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
            e.Property(x => x.RemindersSent).HasColumnName("reminders_sent");
            e.Property(x => x.LastSentAt).HasColumnName("last_sent_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.RespondedAt).HasColumnName("responded_at");
            e.Property(x => x.ResponseIntent).HasColumnName("response_intent").HasMaxLength(16);

            // One dose per patient and time (architecture.md section 7): the guard against double doses.
            e.HasIndex(x => new { x.PatientId, x.ScheduledAt }).IsUnique().HasDatabaseName("ux_dose_events_patient_id_scheduled_at");

            // For the "what is still pending?" queries: only Pending rows are in this index, so it stays small.
            e.HasIndex(x => x.ScheduledAt).HasDatabaseName("ix_dose_events_pending_scheduled_at").HasFilter("status = 'Pending'");
        });
    }
}
