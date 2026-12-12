using System.Text.Json;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using DawaiSehat.Contracts;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Alerts;

public enum HandleResult
{
    /// <summary>The event was saved: for a missed dose or unwell event the alert (the WhatsApp message was tried; it may have failed, see the alert row), for a taken dose the dose status.</summary>
    Applied,

    /// <summary>The event id was already processed (second delivery). Nothing changed.</summary>
    Duplicate,

    /// <summary>The patient is not in Care's database. Nothing to alert; skipped.</summary>
    UnknownPatient,

    /// <summary>The message could not be read as a DoseMissed, DoseTaken or PatientUnwell event. Skip it, never retry it. An unknown event type counts as unreadable, so a newer Reminder can never block an older Care.</summary>
    Unreadable,
}

/// <summary>
/// Turns one Kafka event into a caregiver alert:
/// 1. in ONE transaction: remember the event id (processed_events) and save the alert row;
/// 2. only then try the WhatsApp message once (AlertWhatsappSender). The dashboard therefore always shows the alert.
///    If the send fails, or the app stops before it, AlertRetryService sends it again (max 5 tries, alerts younger than
///    24 hours). A redelivered event is a duplicate and is skipped, so the retry job is the only one that sends again.
/// Logs ids and error types only: never names, numbers, medicines or message text.
///
/// The "today" table dose_status is kept too, but it never puts an alert at risk:
/// - DoseMissed: the alert transaction is exactly as it was before dose_status existed. The "Missed" status row is written
///   AFTER that commit, best effort (an error is logged with ids and error type, never thrown, so it can never block the
///   offset or the WhatsApp message). If the app stops in between, that dose simply shows no status.
/// - DoseTaken: no alert and no WhatsApp message; the status row is written together with processed_events, in one
///   transaction (a permanent data error is skipped by the consumer like for every event).
/// Taken beats Missed, whatever the order of arrival.
///
/// Unknown patient: the event is skipped and its offset committed, because without the patient the caregiver is unknown.
/// A DoseMissed or DoseTaken is logged as a warning. A PatientUnwell is logged as an ERROR: it is a safety event, so a lost one must be
/// noticed in the logs (trade-off: Error level can make a harmless case, such as an old event for a deleted patient, look
/// alarming; ids in the log let you check).
/// </summary>
public sealed class AlertEventHandler(
    CareDbContext db, AlertWhatsappSender whatsapp, TimeProvider clock, ILogger<AlertEventHandler> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<HandleResult> HandleAsync(string? eventType, string payload, CancellationToken cancellationToken)
    {
        var parsed = Read(eventType, payload);
        if (parsed is null) return HandleResult.Unreadable;

        var patient = await db.Patients.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == parsed.PatientId, cancellationToken);
        if (patient is null)
        {
            if (parsed.Kind == EventKind.PatientUnwell)
                logger.LogError("Unwell event {EventId} is for unknown patient {PatientId}; NO alert was made.", parsed.EventId, parsed.PatientId);
            else
                logger.LogWarning("Event {EventId} is for unknown patient {PatientId}; skipped.", parsed.EventId, parsed.PatientId);
            return HandleResult.UnknownPatient;
        }

        if (parsed.Kind == EventKind.DoseTaken)
            return await SaveTakenOnceAsync(parsed, cancellationToken) ? HandleResult.Applied : HandleResult.Duplicate;

        var alert = await SaveAlertOnceAsync(parsed, patient, cancellationToken);
        if (alert is null) return HandleResult.Duplicate;

        if (parsed.Kind == EventKind.DoseMissed) await TrySaveMissedStatusAsync(parsed, cancellationToken);

        // The first try counts as attempt 1. If it fails, AlertRetryService sends the message again later.
        await whatsapp.TrySendAsync(alert.Id, cancellationToken);
        return HandleResult.Applied;
    }

    /// <summary>Saves processed_events and the dose status "Taken" together. False when the event was handled before.</summary>
    private async Task<bool> SaveTakenOnceAsync(ParsedEvent parsed, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.GetUtcNow();

        if (!await TryRememberEventAsync(parsed.EventId, now, cancellationToken)) return false;
        await UpsertDoseStatusAsync(parsed, DoseOutcome.Taken, parsed.TakenAt!.Value, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Dose {DoseId} of patient {PatientId} is Taken.", parsed.DoseId, parsed.PatientId);
        return true;
    }

    /// <summary>Saves processed_events and the alert together. Null when the event was handled before.</summary>
    private async Task<CaregiverAlert?> SaveAlertOnceAsync(ParsedEvent parsed, Patient patient, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.GetUtcNow();

        if (!await TryRememberEventAsync(parsed.EventId, now, cancellationToken)) return null;

        var alert = new CaregiverAlert
        {
            Id = Guid.CreateVersion7(),
            SourceEventId = parsed.EventId,
            CaregiverId = patient.CaregiverId,
            PatientId = patient.Id,
            Type = parsed.AlertType,
            DoseId = parsed.DoseId,
            ScheduledAt = parsed.ScheduledAt,
            Medicines = parsed.Medicines,
            CreatedAt = now,
        };
        db.CaregiverAlerts.Add(alert);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Alert {AlertId} ({Type}) saved for patient {PatientId}.", alert.Id, alert.Type, patient.Id);
        return alert;
    }

    /// <summary>
    /// Best effort, after the alert is committed: the "today" screen is not worth losing or delaying an alert. Never throws
    /// (except when the app is shutting down). Runs outside any transaction, so a failure leaves nothing half done.
    /// </summary>
    private async Task TrySaveMissedStatusAsync(ParsedEvent parsed, CancellationToken cancellationToken)
    {
        try
        {
            await UpsertDoseStatusAsync(parsed, DoseOutcome.Missed, clock.GetUtcNow(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError("Saving the Missed dose status failed: event {EventId}, patient {PatientId}, dose {DoseId}, {ErrorType}",
                parsed.EventId, parsed.PatientId, parsed.DoseId, e.GetType().Name);
        }
    }

    /// <summary>
    /// "Insert unless it exists", decided by the database (the primary key), so two readers cannot both win.
    /// Must run inside the caller's transaction. False = this event was handled before.
    /// </summary>
    private async Task<bool> TryRememberEventAsync(Guid eventId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var firstTime = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO processed_events (event_id, processed_at)
            VALUES ({eventId}, {now})
            ON CONFLICT (event_id) DO NOTHING
            """, cancellationToken);
        if (firstTime == 0) logger.LogInformation("Event {EventId} already processed; skipped.", eventId);
        return firstTime == 1;
    }

    /// <summary>
    /// One row per dose (patient + scheduled time). "Taken beats Missed" is decided by the database in one statement:
    /// an existing Taken row is never changed (the WHERE of the update), a Missed row is replaced by a Taken, and
    /// the order in which the two events arrive does not matter. <paramref name="at"/> becomes updated_at: the time the
    /// patient said "taken" for Taken, the time Care wrote the row for Missed.
    /// </summary>
    private async Task UpsertDoseStatusAsync(ParsedEvent parsed, string status, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO dose_status (patient_id, scheduled_at, dose_id, status, updated_at)
            VALUES ({parsed.PatientId}, {parsed.ScheduledAt!.Value}, {parsed.DoseId!.Value}, {status}, {at})
            ON CONFLICT (patient_id, scheduled_at) DO UPDATE
            SET dose_id = EXCLUDED.dose_id, status = EXCLUDED.status, updated_at = EXCLUDED.updated_at
            WHERE dose_status.status <> {DoseOutcome.Taken}
            """, cancellationToken);
    }

    // ---- reading and checking the message. Anything wrong = null = "unreadable". ----

    private enum EventKind { DoseMissed, DoseTaken, PatientUnwell }

    private sealed record ParsedEvent(
        EventKind Kind, Guid EventId, Guid PatientId, Guid? DoseId, DateTimeOffset? ScheduledAt, string? Medicines,
        DateTimeOffset? TakenAt = null)
    {
        /// <summary>The alert type of a DoseMissed or PatientUnwell. A DoseTaken makes no alert.</summary>
        public string AlertType => Kind switch
        {
            EventKind.DoseMissed => Domain.AlertType.Missed,
            EventKind.PatientUnwell => Domain.AlertType.Unwell,
            _ => throw new InvalidOperationException("A DoseTaken event makes no alert."),
        };
    }

    private static ParsedEvent? Read(string? eventType, string payload) => eventType switch
    {
        nameof(DoseMissed) => ReadDoseMissed(payload),
        nameof(DoseTaken) => ReadDoseTaken(payload),
        nameof(PatientUnwell) => ReadPatientUnwell(payload),
        _ => null, // missing or unknown event type
    };

    private static ParsedEvent? ReadDoseMissed(string payload)
    {
        var evt = Deserialize<DoseMissed>(payload);
        if (evt is null || evt.EventId == Guid.Empty || evt.PatientId == Guid.Empty || evt.DoseId == Guid.Empty) return null;
        if (evt.ScheduledAt == default || string.IsNullOrWhiteSpace(evt.Medicines) || evt.Medicines.Contains('\0')) return null;

        return new ParsedEvent(EventKind.DoseMissed, evt.EventId, evt.PatientId, evt.DoseId,
            evt.ScheduledAt.ToUniversalTime(), Truncate(evt.Medicines.Trim(), CaregiverAlert.MaxMedicinesLength));
    }

    private static ParsedEvent? ReadDoseTaken(string payload)
    {
        var evt = Deserialize<DoseTaken>(payload);
        if (evt is null || evt.EventId == Guid.Empty || evt.PatientId == Guid.Empty || evt.DoseId == Guid.Empty) return null;
        if (evt.ScheduledAt == default || evt.TakenAt == default) return null;

        return new ParsedEvent(EventKind.DoseTaken, evt.EventId, evt.PatientId, evt.DoseId, evt.ScheduledAt.ToUniversalTime(), null,
            evt.TakenAt.ToUniversalTime());
    }

    private static ParsedEvent? ReadPatientUnwell(string payload)
    {
        var evt = Deserialize<PatientUnwell>(payload);
        if (evt is null || evt.EventId == Guid.Empty || evt.PatientId == Guid.Empty) return null;

        return new ParsedEvent(EventKind.PatientUnwell, evt.EventId, evt.PatientId, null, null, null);
    }

    // A missed-dose alert is safety information: a very long medicine list is cut, not dropped.
    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        var length = char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength; // never cut a pair in half
        return text[..length];
    }

    private static T? Deserialize<T>(string payload) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(payload, Json); }
        catch (JsonException) { return null; }
    }
}
