using System.Text.Json;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using DawaiSehat.Contracts;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Alerts;

public enum HandleResult
{
    /// <summary>The alert was saved (the WhatsApp message was tried; it may have failed, see the alert row).</summary>
    Applied,

    /// <summary>The event id was already processed (second delivery). Nothing changed.</summary>
    Duplicate,

    /// <summary>The patient is not in Care's database. Nothing to alert; skipped.</summary>
    UnknownPatient,

    /// <summary>The message could not be read as a DoseMissed or PatientUnwell event. Skip it, never retry it.</summary>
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
/// Unknown patient: the event is skipped and its offset committed, because without the patient the caregiver is unknown.
/// A DoseMissed is logged as a warning. A PatientUnwell is logged as an ERROR: it is a safety event, so a lost one must be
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
            if (parsed.Type == AlertType.Unwell)
                logger.LogError("Unwell event {EventId} is for unknown patient {PatientId}; NO alert was made.", parsed.EventId, parsed.PatientId);
            else
                logger.LogWarning("Event {EventId} is for unknown patient {PatientId}; skipped.", parsed.EventId, parsed.PatientId);
            return HandleResult.UnknownPatient;
        }

        var alert = await SaveAlertOnceAsync(parsed, patient, cancellationToken);
        if (alert is null) return HandleResult.Duplicate;

        // The first try counts as attempt 1. If it fails, AlertRetryService sends the message again later.
        await whatsapp.TrySendAsync(alert.Id, cancellationToken);
        return HandleResult.Applied;
    }

    /// <summary>Saves processed_events and the alert together. Null when the event was handled before.</summary>
    private async Task<CaregiverAlert?> SaveAlertOnceAsync(ParsedEvent parsed, Patient patient, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.GetUtcNow();

        // "Insert unless it exists", decided by the database (the primary key), so two readers cannot both win.
        var firstTime = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO processed_events (event_id, processed_at)
            VALUES ({parsed.EventId}, {now})
            ON CONFLICT (event_id) DO NOTHING
            """, cancellationToken);
        if (firstTime == 0)
        {
            logger.LogInformation("Event {EventId} already processed; skipped.", parsed.EventId);
            return null;
        }

        var alert = new CaregiverAlert
        {
            Id = Guid.CreateVersion7(),
            SourceEventId = parsed.EventId,
            CaregiverId = patient.CaregiverId,
            PatientId = patient.Id,
            Type = parsed.Type,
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

    // ---- reading and checking the message. Anything wrong = null = "unreadable". ----

    private sealed record ParsedEvent(
        Guid EventId, Guid PatientId, string Type, Guid? DoseId, DateTimeOffset? ScheduledAt, string? Medicines);

    private static ParsedEvent? Read(string? eventType, string payload) => eventType switch
    {
        nameof(DoseMissed) => ReadDoseMissed(payload),
        nameof(PatientUnwell) => ReadPatientUnwell(payload),
        _ => null, // missing or unknown event type
    };

    private static ParsedEvent? ReadDoseMissed(string payload)
    {
        var evt = Deserialize<DoseMissed>(payload);
        if (evt is null || evt.EventId == Guid.Empty || evt.PatientId == Guid.Empty || evt.DoseId == Guid.Empty) return null;
        if (evt.ScheduledAt == default || string.IsNullOrWhiteSpace(evt.Medicines) || evt.Medicines.Contains('\0')) return null;

        return new ParsedEvent(evt.EventId, evt.PatientId, AlertType.Missed, evt.DoseId,
            evt.ScheduledAt.ToUniversalTime(), Truncate(evt.Medicines.Trim(), CaregiverAlert.MaxMedicinesLength));
    }

    private static ParsedEvent? ReadPatientUnwell(string payload)
    {
        var evt = Deserialize<PatientUnwell>(payload);
        if (evt is null || evt.EventId == Guid.Empty || evt.PatientId == Guid.Empty) return null;

        return new ParsedEvent(evt.EventId, evt.PatientId, AlertType.Unwell, null, null, null);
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
