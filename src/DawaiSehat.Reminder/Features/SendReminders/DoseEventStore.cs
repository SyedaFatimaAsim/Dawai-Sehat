using DawaiSehat.Reminder.Data;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>What the scheduler needs to know about a dose row before it sends.</summary>
public record DoseToSend(Guid Id, string Medicines, bool NeedsReminder);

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
}
