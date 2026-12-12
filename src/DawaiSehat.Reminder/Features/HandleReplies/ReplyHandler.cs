using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Data.Outbox;
using DawaiSehat.Reminder.Domain;
using DawaiSehat.Reminder.Features.ReceiveReplies;
using DawaiSehat.Reminder.Messaging.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Reminder.Features.HandleReplies;

/// <summary>
/// Connects a patient's text reply to the dose it answers, and handles STOP.
///
/// Rules in plain words:
/// - Unknown sender: nothing happens.
/// - SAFETY FIRST: a reply that reads as unwell ALWAYS gets the fixed safety message. It does not depend on a pending
///   dose, the dose status, an opt-out, IsActive or how old the message is. Marking the dose Unwell is best effort
///   (only for an active, not opted-out patient); if that update fails, the error type is logged and the message is still sent.
///   The send is tried twice before giving up. After it (also when it failed) one PatientUnwell event is written to the
///   outbox, best effort: if that write fails the error type is logged and nothing else changes.
/// - STOP is checked on the whole message only ("stop", any case, spaces, surrounding punctuation or emoji are ok).
///   Only an active patient can opt out. It sets opted_out_at once, sends a fixed confirmation (also tried twice)
///   and does nothing else. STOP twice is fine: the date is kept, the confirmation is sent again.
/// - Every other intent: ignored for an inactive or opted-out patient (no change, no answer).
/// - Time: "at" is Meta's SentAt (or now when missing; never more than 1 minute in the future). The reply belongs to
///   the newest Pending dose due in the 2 hours before "at". A non-unwell reply older than 10 minutes (a late redelivery)
///   changes nothing and gets no answer.
/// - The dose update is "UPDATE ... WHERE status = 'Pending'", so two parallel replies change the dose once, and only
///   the reply that really changed it gets an answer.
/// - A Taken reply that changes the dose also writes one DoseTaken outbox row in the same transaction (for Care's "today"
///   screen). If that write fails, the dose is still marked Taken without the event and the patient is still thanked.
/// - Later and NotTaken keep the dose Pending (the patient can still say "le li" afterwards); only the intent is stored.
/// - If sending a normal answer fails after the update, the status stays changed and the exception goes to the caller,
///   which logs it. No second attempt there: a missing thank-you is better than a repeated message.
/// - Logs only patient id, dose id and error type. Never numbers, names or message text.
/// </summary>
public class ReplyHandler(
    ReminderDbContext db,
    IWhatsappSender sender,
    TimeProvider clock,
    ILogger<ReplyHandler> logger) : IReplyHandler
{
    /// <summary>A reply counts for a dose that was due at most this long before the reply was sent.</summary>
    public static readonly TimeSpan ReplyWindow = TimeSpan.FromHours(2);

    /// <summary>A non-unwell reply sent longer ago than this is a stale redelivery and is ignored.</summary>
    public static readonly TimeSpan MaxReplyAge = TimeSpan.FromMinutes(10);

    /// <summary>Meta's clock may be a little ahead of ours; more than this is not believed.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(1);

    // The whole message must be one of these (after trim, lower-case, spaces collapsed).
    // Only English "stop": the welcome message promises exactly this word. Urdu words can be added after review.
    private static readonly string[] StopWords = ["stop"];

    public async Task HandleAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        if (message.Type != InboundMessageType.Text || string.IsNullOrWhiteSpace(message.Body)) return;

        // No IsActive filter: an unwell patient must be answered even if the account is inactive.
        var patient = await db.Patients.AsNoTracking()
            .Where(p => p.WhatsappNumber == message.From)
            .OrderByDescending(p => p.IsActive)
            .FirstOrDefaultAsync(cancellationToken);
        if (patient is null) return;

        var now = clock.GetUtcNow().ToUniversalTime();
        var at = ReplyTime(message.SentAt, now);

        if (patient.IsActive && IsStop(message.Body))
        {
            await OptOutAsync(patient, now, cancellationToken);
            return;
        }

        var intent = ReplyParser.Parse(message.Body);
        var canChangeDoses = patient.IsActive && patient.OptedOutAt is null;

        if (intent == ReplyIntent.Unwell)
        {
            if (canChangeDoses) await TryMarkUnwellAsync(patient.Id, at, cancellationToken);
            try
            {
                await SendTwiceAsync(patient, ReplyTexts.Unwell, cancellationToken);
            }
            finally
            {
                // After the safety message, and also when both sends failed: the caregiver should still hear about it.
                await TryWriteUnwellEventAsync(patient.Id, now);
            }
            return;
        }

        if (!canChangeDoses) return;
        if (now - at > MaxReplyAge) return; // stale redelivery: do not touch a newer dose

        var dose = await FindDoseAsync(patient.Id, at, cancellationToken);
        if (dose is null) return;

        var answer = await ApplyAsync(patient.Id, dose, intent, at, now, cancellationToken);
        if (answer is not null)
        {
            await sender.SendMessageAsync(patient.WhatsappNumber, answer);
            logger.LogInformation("Reply handled: patient {PatientId}, dose {DoseId}, intent {Intent}", patient.Id, dose.Id, intent);
        }
    }

    private static DateTimeOffset ReplyTime(DateTimeOffset? sentAt, DateTimeOffset now)
    {
        var at = sentAt?.ToUniversalTime() ?? now;
        return at - now > MaxClockSkew ? now : at;
    }

    private static bool IsStop(string body)
    {
        var normalized = Regex.Replace(TrimEdges(body), @"\s+", " ").ToLowerInvariant();
        return StopWords.Contains(normalized);
    }

    // Removes punctuation, symbols (emoji too) and whitespace at the start and end only: "Stop.", "STOP!", "stop 🙏".
    // Works on runes, because an emoji is two chars.
    private static string TrimEdges(string text)
    {
        var runes = text.EnumerateRunes().ToList();
        var start = 0;
        var end = runes.Count;
        while (start < end && IsEdgeNoise(runes[start])) start++;
        while (end > start && IsEdgeNoise(runes[end - 1])) end--;
        return string.Concat(runes.Skip(start).Take(end - start));
    }

    private static bool IsEdgeNoise(Rune rune) =>
        Rune.IsPunctuation(rune) || Rune.IsSymbol(rune) || Rune.IsWhiteSpace(rune)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format;

    private async Task OptOutAsync(PatientRow patient, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Only when still null: the first STOP date is kept.
        await db.Patients.Where(p => p.Id == patient.Id && p.OptedOutAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.OptedOutAt, now), cancellationToken);
        await SendTwiceAsync(patient, ReplyTexts.StopConfirmation, cancellationToken);
        logger.LogInformation("Patient {PatientId} opted out", patient.Id);
    }

    // For safety texts and STOP: one more try if the first send fails. If the second fails too, the exception goes
    // to the caller (which logs the type). Only the error type is logged here.
    private async Task SendTwiceAsync(PatientRow patient, string text, CancellationToken cancellationToken)
    {
        try
        {
            await sender.SendMessageAsync(patient.WhatsappNumber, text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A timeout (TaskCanceledException while the token is NOT cancelled) lands here too: the second try must happen.
            logger.LogError("Send failed, trying once more: patient {PatientId}, {ErrorType}", patient.Id, ex.GetType().Name);
            await sender.SendMessageAsync(patient.WhatsappNumber, text);
        }
    }

    // Best effort: the safety message must go out even when the database update fails.
    private async Task TryMarkUnwellAsync(Guid patientId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        try
        {
            var dose = await FindDoseAsync(patientId, at, cancellationToken);
            if (dose is not null)
                await ChangeStatusAsync(dose.Id, DoseStatus.Unwell, nameof(ReplyIntent.Unwell), at, "", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Marking dose unwell failed: patient {PatientId}, {ErrorType}", patientId, ex.GetType().Name);
        }
    }

    // Best effort, like marking the dose: the patient already got the safety message, so a database problem here only
    // means the caregiver is not alerted. Logged by error type. One event per processed message (the webhook
    // store already drops a message that Meta delivers twice).
    private async Task TryWriteUnwellEventAsync(Guid patientId, DateTimeOffset now)
    {
        try
        {
            OutboxWriter.Add(db, new PatientUnwell(Guid.CreateVersion7(), now, patientId));
            // CancellationToken.None on purpose: this runs in a finally after the safety message, and the alert must be
            // written even if the request is being cancelled. Any exception (also a timeout) is logged below.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear(); // a failed row must not be retried by a later SaveChanges
            logger.LogError("Writing the unwell event failed: patient {PatientId}, {ErrorType}", patientId, ex.GetType().Name);
        }
    }

    /// <summary>The Pending dose a reply is about: its id, and when it was due (needed for the DoseTaken event).</summary>
    private sealed record PendingDose(Guid Id, DateTimeOffset ScheduledAt);

    private async Task<PendingDose?> FindDoseAsync(Guid patientId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var earliest = at - ReplyWindow;
        return await db.DoseEvents.AsNoTracking()
            .Where(d => d.PatientId == patientId && d.Status == DoseStatus.Pending
                        && d.ScheduledAt <= at && d.ScheduledAt >= earliest)
            .OrderByDescending(d => d.ScheduledAt)
            .Select(d => new PendingDose(d.Id, d.ScheduledAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>Updates the dose and returns the text to send, or null when nothing must be sent (another reply already won).</summary>
    private async Task<string?> ApplyAsync(Guid patientId, PendingDose dose, ReplyIntent intent, DateTimeOffset at,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var intentName = intent.ToString();
        switch (intent)
        {
            case ReplyIntent.Taken:
                return await MarkTakenAsync(patientId, dose, at, now, cancellationToken);
            case ReplyIntent.Later:
                return await KeepPendingAsync(dose.Id, intentName, at, ReplyTexts.Later, cancellationToken);
            case ReplyIntent.NotTaken:
                return await KeepPendingAsync(dose.Id, intentName, at, ReplyTexts.NotTaken, cancellationToken);
            default:
                return ReplyTexts.Unknown; // not understood: ask, change nothing
        }
    }

    /// <summary>
    /// Pending -> Taken and the DoseTaken outbox row in ONE transaction (same pattern as DoseEventStore.MarkMissedAsync).
    /// The event is only for the caregiver's "today" screen, so the patient's thank-you must never depend on it:
    /// 1. The transaction is tried twice (a short database hiccup is not a reason to lose the event).
    /// 2. After an error, the dose is checked first: the commit may have succeeded before the error reached us. If this very
    ///    reply already made the dose Taken, the event is saved too and the thank-you is sent.
    /// 3. If both tries fail, the error type is logged and the dose is marked Taken WITHOUT the event, then the thank-you is
    ///    sent as usual. A lost event only means the dashboard shows "No record" for that dose.
    /// Returns the thank-you text, or null when another reply already changed the dose.
    /// </summary>
    private async Task<string?> MarkTakenAsync(Guid patientId, PendingDose dose, DateTimeOffset at, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                return await MarkTakenWithEventAsync(patientId, dose, at, now, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                db.ChangeTracker.Clear(); // a failed outbox row must not be retried by a later SaveChanges
                logger.LogError("Writing the taken event failed (try {Attempt}): patient {PatientId}, dose {DoseId}, {ErrorType}",
                    attempt, patientId, dose.Id, ex.GetType().Name);
            }

            if (await IsTakenByThisReplyAsync(dose.Id, at, cancellationToken)) return ReplyTexts.Taken;
        }

        // The transaction was rolled back, so the dose is Pending again: change it without the event.
        var answer = await ChangeStatusAsync(dose.Id, DoseStatus.Taken, nameof(ReplyIntent.Taken), at, ReplyTexts.Taken, cancellationToken);
        if (answer is not null) return answer;

        // 0 rows changed: either another reply won (no answer), or an earlier try of THIS reply did commit.
        return await IsTakenByThisReplyAsync(dose.Id, at, cancellationToken) ? ReplyTexts.Taken : null;
    }

    // Only used after an error: the dose is Taken, by a Taken reply with this very reply time.
    private Task<bool> IsTakenByThisReplyAsync(Guid doseId, DateTimeOffset at, CancellationToken cancellationToken) =>
        db.DoseEvents.AsNoTracking().AnyAsync(d => d.Id == doseId && d.Status == DoseStatus.Taken
            && d.ResponseIntent == nameof(ReplyIntent.Taken) && d.RespondedAt == at, cancellationToken);

    private async Task<string?> MarkTakenWithEventAsync(Guid patientId, PendingDose dose, DateTimeOffset at, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // "WHERE status = 'Pending'" has one winner: only the reply that changed the row writes the event.
        var changed = await db.DoseEvents.Where(d => d.Id == dose.Id && d.Status == DoseStatus.Pending)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Status, DoseStatus.Taken)
                .SetProperty(d => d.RespondedAt, at)
                .SetProperty(d => d.ResponseIntent, nameof(ReplyIntent.Taken)), cancellationToken);
        if (changed != 1) return null; // another reply won; nothing written, the transaction is rolled back on dispose

        OutboxWriter.Add(db, new DoseTaken(Guid.CreateVersion7(), now, patientId, dose.Id, dose.ScheduledAt, at));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ReplyTexts.Taken;
    }

    private async Task<string?> ChangeStatusAsync(Guid doseId, string status, string intentName, DateTimeOffset at,
        string answer, CancellationToken cancellationToken)
    {
        var changed = await db.DoseEvents.Where(d => d.Id == doseId && d.Status == DoseStatus.Pending)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.Status, status)
                .SetProperty(d => d.RespondedAt, at)
                .SetProperty(d => d.ResponseIntent, intentName), cancellationToken);
        return changed == 1 ? answer : null;
    }

    private async Task<string?> KeepPendingAsync(Guid doseId, string intentName, DateTimeOffset at,
        string answer, CancellationToken cancellationToken)
    {
        var changed = await db.DoseEvents.Where(d => d.Id == doseId && d.Status == DoseStatus.Pending)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.RespondedAt, at)
                .SetProperty(d => d.ResponseIntent, intentName), cancellationToken);
        return changed == 1 ? answer : null;
    }
}
