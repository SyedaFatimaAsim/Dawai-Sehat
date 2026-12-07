using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Domain;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>What one tick did: reminders sent, and doses or patients that failed or were skipped for bad data.</summary>
public readonly record struct TickResult(int Sent, int Failed);

/// <summary>
/// Background job. Every tick (30 seconds by default) it asks: "which doses are due right now?", creates ONE dose row
/// per patient and time, and sends the approved dose_reminder template.
///
/// Safety in plain words:
/// - The unique index on dose_events means running twice never makes two doses.
/// - A failed send leaves reminders_sent = 0, so the next tick tries again until the 10 minute grace window ends.
/// - One failing dose never stops the patient's other doses, and one bad patient never stops the other patients.
/// - Patients are handled one after the other: a slow sender delays the patients behind it.
/// - Assumes ONE Reminder instance. With several, two could send at the same moment; a Redis lock is the follow-up.
/// - Logs only counts, patient ids and dose ids. Never numbers, names or medicine names.
/// </summary>
public class ReminderScheduler(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    IOptions<ReminderSchedulerOptions> options,
    ILogger<ReminderScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // TickSeconds is checked at start (1 to 3600, see AddReminderScheduler).
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.TickSeconds), clock);

        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // the app is stopping
            }
            catch (Exception ex)
            {
                // For example the database is down. Log the type only and try again at the next tick.
                logger.LogError("Reminder scheduler tick failed: {ErrorType}", ex.GetType().Name);
            }
        }
        while (await WaitForNextTickAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// One look at the clock: send every reminder that is due now. Public so tests can run a single tick.
    /// Returns how many reminders were sent and how many doses or patients failed (also skipped bad data).
    /// </summary>
    public async Task<TickResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReminderDbContext>();

        // Inactive and opted-out (STOP) patients never get a reminder.
        var patients = await db.Patients.AsNoTracking()
            .Where(p => p.IsActive && p.OptedOutAt == null)
            .ToListAsync(cancellationToken);

        var patientIds = patients.Select(p => p.Id).ToList();
        var schedulesByPatient = (await db.PatientSchedules.AsNoTracking()
                .Where(s => patientIds.Contains(s.PatientId))
                .ToListAsync(cancellationToken))
            .ToLookup(s => s.PatientId);

        var total = new TickResult(0, 0);
        foreach (var patient in patients)
        {
            var result = await RemindPatientAsync(scope.ServiceProvider, patient, schedulesByPatient[patient.Id], now, cancellationToken);
            total = new TickResult(total.Sent + result.Sent, total.Failed + result.Failed);
        }

        if (total.Sent > 0)
            logger.LogInformation("Reminder tick: {Count} reminders sent", total.Sent);
        if (total.Failed > 0)
            logger.LogWarning("Reminder tick: {Count} failures", total.Failed);

        return total;
    }

    /// <summary>
    /// Sends the due reminders of one patient. A failing dose is counted and logged, and the next dose of the same
    /// patient still gets its turn. The outer catch is only for patient-level problems (for example bad schedule data).
    /// </summary>
    private async Task<TickResult> RemindPatientAsync(IServiceProvider services, PatientRow patient,
        IEnumerable<PatientScheduleRow> schedules, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!TryFindZone(patient, out var zone)) return new TickResult(0, 1);

        var store = services.GetRequiredService<DoseEventStore>();
        var sender = services.GetRequiredService<IWhatsappSender>();
        var templates = services.GetRequiredService<WhatsappTemplates>();

        var sent = 0;
        var failed = 0;
        try
        {
            var entries = schedules.Select(s => new ScheduleEntry(
                s.MedicationName, s.Strength, s.StartDate, s.EndDate, s.TimeOfDay, s.DaysOfWeek));

            foreach (var due in DueDoseCalculator.Calculate(now, zone, entries))
            {
                Guid? doseId = null;
                try
                {
                    var dose = await store.EnsureDoseAsync(patient.Id, due.ScheduledAt, due.Medicines, cancellationToken);
                    doseId = dose.Id;
                    if (!dose.NeedsReminder) continue;

                    // Throws for an empty or too long value: this dose counts as failed and the next one goes on.
                    var template = templates.DoseReminder(patient.Name, dose.Medicines);
                    await sender.SendTemplateAsync(patient.WhatsappNumber, template);
                    await store.MarkReminderSentAsync(dose.Id, cancellationToken);

                    logger.LogInformation("Dose reminder sent: dose {DoseId}", dose.Id);
                    sent++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Ids and error type only: the message of a sender error may contain private data.
                    logger.LogError("Reminder failed for patient {PatientId}, dose {DoseId}: {ErrorType}",
                        patient.Id, doseId, ex.GetType().Name);
                    failed++;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Reminder failed for patient {PatientId}: {ErrorType}", patient.Id, ex.GetType().Name);
            failed++;
        }

        return new TickResult(sent, failed);
    }

    private bool TryFindZone(PatientRow patient, out TimeZoneInfo zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(patient.TimeZone);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning("Patient {PatientId} has an unknown time zone, skipped", patient.Id);
            zone = TimeZoneInfo.Utc;
            return false;
        }
    }
}
