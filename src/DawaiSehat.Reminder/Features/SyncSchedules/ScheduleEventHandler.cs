using System.Globalization;
using System.Text.Json;
using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Reminder.Features.SyncSchedules;

public enum HandleResult
{
    /// <summary>The event changed the database.</summary>
    Applied,

    /// <summary>The event id was already processed (second delivery). Nothing changed.</summary>
    Duplicate,

    /// <summary>A newer event for the same patient was applied before. This older one is ignored.</summary>
    Stale,

    /// <summary>The message could not be read as the expected event. Skip it, never retry it.</summary>
    Unreadable,
}

/// <summary>
/// Applies one Kafka message to Reminder's own tables, in ONE database transaction:
/// 1. remember the event id in processed_events (already there = duplicate, stop);
/// 2. apply the change (schedule snapshot = replace the patient's rows; patient event = upsert the patient).
/// Either both happen or neither, so a crash in the middle leaves nothing half done, and Kafka just delivers again.
/// </summary>
public sealed class ScheduleEventHandler(ReminderDbContext db, TimeProvider clock, ILogger<ScheduleEventHandler> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<HandleResult> HandleAsync(string topic, string payload, CancellationToken cancellationToken) =>
        topic switch
        {
            Topics.Patients => HandlePatientAsync(payload, cancellationToken),
            Topics.Medications => HandleScheduleAsync(payload, cancellationToken),
            _ => Task.FromResult(HandleResult.Unreadable),
        };

    private async Task<HandleResult> HandlePatientAsync(string payload, CancellationToken cancellationToken)
    {
        var evt = ReadPatientEvent(payload);
        if (evt is null) return HandleResult.Unreadable;

        return await RunOnceAsync(evt.EventId, cancellationToken, async () =>
        {
            // Insert, or update only when this event is not older than the one already applied.
            // <= on purpose: on equal OccurredAt both events apply and the last to arrive wins (see the schedule handler).
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO patients (id, name, whatsapp_number, language, time_zone, is_active, applied_at)
                VALUES ({evt.PatientId}, {evt.Name}, {evt.WhatsappNumber}, {evt.Language}, {evt.TimeZone}, {evt.IsActive}, {evt.OccurredAt.ToUniversalTime()})
                ON CONFLICT (id) DO UPDATE SET
                    name = EXCLUDED.name, whatsapp_number = EXCLUDED.whatsapp_number, language = EXCLUDED.language,
                    time_zone = EXCLUDED.time_zone, is_active = EXCLUDED.is_active, applied_at = EXCLUDED.applied_at
                WHERE patients.applied_at <= EXCLUDED.applied_at
                """, cancellationToken);
            return changed == 1;
        });
    }

    private async Task<HandleResult> HandleScheduleAsync(string payload, CancellationToken cancellationToken)
    {
        if (!TryReadScheduleEvent(payload, out var evt, out var rows)) return HandleResult.Unreadable;

        return await RunOnceAsync(evt.EventId, cancellationToken, async () =>
        {
            // The version row says which snapshot is newest. 0 rows changed = we already have a newer one.
            // The comparison is <= (not <) on purpose: two different events can carry the same OccurredAt
            // (same clock tick). Both must apply, and the one that arrives last wins, so an event is never dropped
            // only because of a tie. Only a strictly older event is Stale.
            var isNewest = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO schedule_versions (patient_id, applied_at)
                VALUES ({evt.PatientId}, {evt.OccurredAt.ToUniversalTime()})
                ON CONFLICT (patient_id) DO UPDATE SET applied_at = EXCLUDED.applied_at
                WHERE schedule_versions.applied_at <= EXCLUDED.applied_at
                """, cancellationToken);
            if (isNewest == 0) return false;

            // Snapshot = the complete list. Replace this patient's rows; other patients are not touched.
            await db.PatientSchedules.Where(s => s.PatientId == evt.PatientId).ExecuteDeleteAsync(cancellationToken);
            db.PatientSchedules.AddRange(rows);
            await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            return true;
        });
    }

    /// <summary>The shared transaction: record the event id first, then apply. Returns Applied or Stale or Duplicate.</summary>
    private async Task<HandleResult> RunOnceAsync(Guid eventId, CancellationToken cancellationToken, Func<Task<bool>> apply)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // "Insert unless it exists", decided by the database (the primary key), so two readers cannot both win.
        var firstTime = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO processed_events (event_id, processed_at)
            VALUES ({eventId}, {clock.GetUtcNow()})
            ON CONFLICT (event_id) DO NOTHING
            """, cancellationToken);
        if (firstTime == 0)
        {
            logger.LogInformation("Event {EventId} already processed; skipped.", eventId);
            return HandleResult.Duplicate;
        }

        var applied = await apply();
        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Event {EventId} {Outcome}.", eventId, applied ? "applied" : "ignored (older than the current data)");
        return applied ? HandleResult.Applied : HandleResult.Stale;
    }

    // ---- reading and checking the message. Anything wrong = null / false = "unreadable". ----

    private static PatientRegistered? ReadPatientEvent(string payload)
    {
        var evt = Deserialize<PatientRegistered>(payload);
        if (evt is null || evt.EventId == Guid.Empty || evt.PatientId == Guid.Empty) return null;
        if (string.IsNullOrWhiteSpace(evt.Name) || string.IsNullOrWhiteSpace(evt.WhatsappNumber)
            || string.IsNullOrWhiteSpace(evt.Language) || string.IsNullOrWhiteSpace(evt.TimeZone)) return null;

        // Text that does not fit its column (or has a NUL character) can never be saved: skip, do not retry forever.
        if (!FieldLimits.Fits(evt.Name, FieldLimits.PatientName)
            || !FieldLimits.Fits(evt.WhatsappNumber, FieldLimits.WhatsappNumber)
            || !FieldLimits.Fits(evt.Language, FieldLimits.Language)
            || !FieldLimits.Fits(evt.TimeZone, FieldLimits.TimeZone)) return null;
        return evt;
    }

    private static bool TryReadScheduleEvent(string payload, out MedicationScheduleChanged evt, out List<PatientScheduleRow> rows)
    {
        evt = null!;
        rows = [];

        var read = Deserialize<MedicationScheduleChanged>(payload);
        if (read is null || read.EventId == Guid.Empty || read.PatientId == Guid.Empty || read.Medications is null) return false;

        var built = new List<PatientScheduleRow>();
        foreach (var medication in read.Medications)
        {
            if (medication is null || string.IsNullOrWhiteSpace(medication.Name)
                || string.IsNullOrWhiteSpace(medication.Instructions) || medication.Schedules is null) return false;

            foreach (var schedule in medication.Schedules)
            {
                var row = ToRow(read.PatientId, medication, schedule);
                if (row is null) return false;
                built.Add(row);
            }
        }

        evt = read;
        rows = built;
        return true;
    }

    // One row per medicine time. Returns null when the time or the days are not valid.
    private static PatientScheduleRow? ToRow(Guid patientId, MedicationSnapshot medication, ScheduleSnapshot? schedule)
    {
        if (schedule?.DaysOfWeek is null || schedule.Time is null) return null;
        if (!FieldLimits.Fits(medication.Name, FieldLimits.MedicationName)
            || !FieldLimits.Fits(medication.Strength, FieldLimits.Strength)
            || !FieldLimits.Fits(medication.Instructions, FieldLimits.Instructions)) return null;
        if (!TimeOnly.TryParseExact(schedule.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return null;
        if (schedule.DaysOfWeek.Any(d => d is < 1 or > 7)) return null;

        return new PatientScheduleRow
        {
            Id = Guid.CreateVersion7(),
            PatientId = patientId,
            MedicationId = medication.MedicationId,
            MedicationName = medication.Name,
            Strength = medication.Strength,
            DoseQuantity = medication.DoseQuantity,
            Instructions = medication.Instructions,
            StartDate = medication.StartDate,
            EndDate = medication.EndDate,
            TimeOfDay = time,
            DaysOfWeek = schedule.DaysOfWeek.Select(d => (short)d).ToArray(),
        };
    }

    private static T? Deserialize<T>(string payload) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(payload, Json); }
        catch (JsonException) { return null; }
    }
}
