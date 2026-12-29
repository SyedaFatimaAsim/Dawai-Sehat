using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Data.Outbox;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>What the scheduler needs to know about a dose row before it sends.</summary>
public record DoseToSend(Guid Id, string Medicines, bool NeedsReminder);

/// <summary>A pending dose that is waiting for its second reminder or for the Missed mark. Medicines come from the dose row.</summary>
public record DoseToEscalate(Guid Id, Guid PatientId, DateTimeOffset ScheduledAt, string Medicines);

/// <summary>All database work of the scheduler for the dose_events table.</summary>
public class DoseEventStore(ReminderDbContext db, TimeProvider clock)
{
    /// <summary>
    /// Makes sure the dose row exists and says whether a reminder must still be sent.
    /// One SQL statement: "insert unless this patient already has a dose at this time". The unique index decides,
    /// so two scheduler runs at the same moment still make exactly one row.
    /// If the row already existed, we send only when its reminders_sent is still 0 (an earlier send failed or the
    /// app stopped before sending). A dose whose status already left Pending is never reminded again.
    /// </summary>
    public async Task<DoseToSend> EnsureDoseAsync(Guid patientId, DateTimeOffset scheduledAt, string medicines, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        var scheduledUtc = scheduledAt.ToUniversalTime();

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO dose_events (id, patient_id, scheduled_at, medicines, status, reminders_sent, created_at)
            VALUES ({Guid.CreateVersion7()}, {patientId}, {scheduledUtc}, {medicines}, {DoseStatus.Pending}, 0, {now})
            ON CONFLICT (patient_id, scheduled_at) DO NOTHING
            """, cancellationToken);

        var dose = await db.DoseEvents.AsNoTracking()
            .Where(d => d.PatientId == patientId && d.ScheduledAt == scheduledUtc)
            .Select(d => new { d.Id, d.Medicines, d.Status, d.RemindersSent })
            .SingleAsync(cancellationToken);

        return new DoseToSend(dose.Id, dose.Medicines, dose.Status == DoseStatus.Pending && dose.RemindersSent == 0);
    }

    /// <summary>Called AFTER the message was sent. If the app dies right before this, the next tick sends once more: a double reminder is safer than none.</summary>
    public Task MarkReminderSentAsync(Guid doseId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        return db.DoseEvents.Where(d => d.Id == doseId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.RemindersSent, d => d.RemindersSent + 1)
                .SetProperty(d => d.LastSentAt, now), cancellationToken);
    }

    /// <summary>
    /// How many minutes beyond the configured second-reminder timer a second reminder may still be sent.
    /// After downtime a dose past this is not reminded late: it goes to Missed without a message to the patient.
    /// </summary>
    public const int EscalationGraceMinutes = 10;

    /// <summary>
    /// Pending doses of this patient that got exactly one reminder, at least <paramref name="afterMinutes"/> ago but not
    /// more than <paramref name="afterMinutes"/> + <see cref="EscalationGraceMinutes"/> ago. Oldest first.
    /// </summary>
    public Task<List<DoseToEscalate>> FindDosesForSecondReminderAsync(Guid patientId, int afterMinutes, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        var olderThan = now.AddMinutes(-afterMinutes);
        var newerThan = now.AddMinutes(-(afterMinutes + EscalationGraceMinutes));
        return db.DoseEvents.AsNoTracking()
            .Where(d => d.PatientId == patientId && d.Status == DoseStatus.Pending
                        && d.RemindersSent == 1 && d.LastSentAt <= olderThan && d.LastSentAt > newerThan)
            .OrderBy(d => d.ScheduledAt)
            .Select(d => new DoseToEscalate(d.Id, d.PatientId, d.ScheduledAt, d.Medicines))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// A dose whose last reminder is older than this is never marked Missed (and so never alerts the caregiver).
    /// It stays Pending. This protects against stale alerts: a patient archived and restored hours or days later must
    /// not suddenly produce a "missed dose" alert for an old dose. Same length as the reply window (2 hours): after
    /// that the patient's reply no longer counts for the dose either. Downtime longer than this loses the alert.
    /// </summary>
    public const int MissedMaxAgeMinutes = 120;

    /// <summary>
    /// Pending doses of this patient that are ready for Missed, oldest first:
    /// (a) two reminders, the last one at least <paramref name="missedAfterMinutes"/> ago, or
    /// (b) one reminder that is older than <paramref name="secondReminderAfterMinutes"/> + <see cref="EscalationGraceMinutes"/>
    ///     (the second reminder was too late to send, for example after downtime): Missed without another message.
    /// Doses whose last reminder is older than <see cref="MissedMaxAgeMinutes"/> are left out (never escalated).
    /// </summary>
    public Task<List<DoseToEscalate>> FindDosesToMarkMissedAsync(Guid patientId, int secondReminderAfterMinutes, int missedAfterMinutes,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        var afterSecond = now.AddMinutes(-missedAfterMinutes);
        var tooLateForSecond = now.AddMinutes(-(secondReminderAfterMinutes + EscalationGraceMinutes));
        var tooOld = now.AddMinutes(-MissedMaxAgeMinutes);
        return db.DoseEvents.AsNoTracking()
            .Where(d => d.PatientId == patientId && d.Status == DoseStatus.Pending
                        && d.LastSentAt > tooOld
                        && ((d.RemindersSent == 2 && d.LastSentAt <= afterSecond)
                            || (d.RemindersSent == 1 && d.LastSentAt <= tooLateForSecond)))
            .OrderBy(d => d.ScheduledAt)
            .Select(d => new DoseToEscalate(d.Id, d.PatientId, d.ScheduledAt, d.Medicines))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Called AFTER the second reminder was sent. "WHERE reminders_sent = 1" does NOT make a racing send safe: two ticks
    /// that run at the same moment would both send the message, and only the count stays at 2. This is safe only because
    /// the Redis scheduler lock lets only one tick run at a time. If the lock expires mid-tick or Redis fails open (ADR 003), two ticks can overlap
    /// and a patient can get a duplicate WhatsApp message (the dose row itself is never duplicated).
    /// If the send failed this is not called, reminders_sent stays 1 and the next tick tries again (inside the grace).
    /// </summary>
    public Task MarkSecondReminderSentAsync(Guid doseId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        return db.DoseEvents.Where(d => d.Id == doseId && d.Status == DoseStatus.Pending && d.RemindersSent == 1)
            .ExecuteUpdateAsync(set => set
                .SetProperty(d => d.RemindersSent, 2)
                .SetProperty(d => d.LastSentAt, now), cancellationToken);
    }

    /// <summary>
    /// Marks the dose Missed and writes the DoseMissed outbox row in ONE transaction.
    /// "UPDATE ... WHERE status = 'Pending'" has one winner: only the tick that changed the row writes the event,
    /// so there is exactly one event per dose, and a patient reply that arrived a moment earlier wins over us.
    /// Returns true when this call marked the dose.
    /// </summary>
    public async Task<bool> MarkMissedAsync(DoseToEscalate dose, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var changed = await db.DoseEvents.Where(d => d.Id == dose.Id && d.Status == DoseStatus.Pending)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, DoseStatus.Missed), cancellationToken);
        if (changed != 1) return false; // nothing written; the transaction is rolled back on dispose

        try
        {
            OutboxWriter.Add(db, new DoseMissed(Guid.CreateVersion7(), now, dose.PatientId, dose.Id, dose.ScheduledAt, dose.Medicines));
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch
        {
            // The outbox row must not stay in the change tracker: the next SaveChanges of this scope would try it again.
            db.ChangeTracker.Clear();
            throw;
        }
    }

    /// <summary>The welcome message is tried at most this many times per patient (claimed attempts).</summary>
    public const int MaxWelcomeAttempts = 5;

    /// <summary>
    /// Takes one welcome attempt for the patient BEFORE the message is sent. One guarded UPDATE decides: it changes the row
    /// only while the patient is still not welcomed, the attempts are still the number the caller saw (so two callers with the same view cannot both win), still active, not opted out and under the cap. Exactly one row changed
    /// = this caller may send; 0 = somebody else was faster or the patient left (STOP) in the meantime.
    /// </summary>
    public async Task<bool> ClaimWelcomeAttemptAsync(Guid patientId, int seenAttempts, CancellationToken cancellationToken)
    {
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE patients SET welcome_attempts = welcome_attempts + 1
            WHERE id = {patientId} AND welcomed_at IS NULL AND welcome_attempts = {seenAttempts} AND welcome_attempts < {MaxWelcomeAttempts}
              AND opted_out_at IS NULL AND is_active
            """, cancellationToken);
        return changed == 1;
    }

    /// <summary>
    /// Gives up the welcome for this patient for good (for example the name can never be a valid template parameter):
    /// sets the attempts to the cap, so no later tick tries again and no attempts are burnt on a sure failure.
    /// </summary>
    public async Task SkipWelcomeAsync(Guid patientId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE patients SET welcome_attempts = {MaxWelcomeAttempts} WHERE id = {patientId} AND welcomed_at IS NULL
            """, cancellationToken);
    }

    /// <summary>Called AFTER the welcome was sent. Guarded, so the first success time is never overwritten.</summary>
    public async Task MarkWelcomedAsync(Guid patientId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE patients SET welcomed_at = {now} WHERE id = {patientId} AND welcomed_at IS NULL
            """, cancellationToken);
    }
}
