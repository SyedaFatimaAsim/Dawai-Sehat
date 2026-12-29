using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Domain;
using DawaiSehat.Reminder.Messaging;
using DawaiSehat.Reminder.Messaging.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>What one tick did: reminders sent, and doses or patients that failed or were skipped for bad data.</summary>
/// <remarks>Sent counts first and second reminders. Missed counts doses marked Missed in this tick.</remarks>
public readonly record struct TickResult(int Sent, int Failed, int Missed = 0)
{
    public static TickResult operator +(TickResult a, TickResult b) => new(a.Sent + b.Sent, a.Failed + b.Failed, a.Missed + b.Missed);
}

/// <summary>
/// Background job. Every tick (30 seconds by default) it asks: "which doses are due right now?", creates ONE dose row
/// per patient and time, and sends the approved dose_reminder template.
///
/// Safety in plain words:
/// - The unique index on dose_events means running twice never makes two doses.
/// - A failed send leaves reminders_sent = 0, so the next tick tries again until the 10 minute grace window ends.
/// - One failing dose never stops the patient's other doses, and one bad patient never stops the other patients.
/// - Patients are handled one after the other: a slow sender delays the patients behind it.
/// - Follow-up (EscalatePatientAsync): one second reminder after SecondReminderAfterMinutes without an answer, then Missed (and a
///   DoseMissed outbox event in the same transaction) after MissedAfterSecondMinutes. Opted-out and inactive patients are never escalated.
    ///   After downtime a second reminder is sent only within EscalationGraceMinutes (10) of its due time; a later dose goes to Missed without a message.
/// - Several instances: the whole tick runs only while the Redis lock is held (ISchedulerLock, ADR 003), for at most 80% of its time to live.
///   If Redis cannot be reached the tick runs anyway (fail-open): a missed medicine reminder is worse than a possible duplicate message. The unique index on dose_events only
///   prevents a duplicate dose ROW, NOT a duplicate WhatsApp message: if the lock expires mid-tick or Redis fails open, a patient can get one reminder twice.
/// - Logs only counts, patient ids and dose ids. Never numbers, names or medicine names.
/// </summary>
public class ReminderScheduler(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    IOptions<ReminderSchedulerOptions> options,
    ISchedulerLock schedulerLock,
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

    /// <summary>The tick may use this share of the lock time to live; the rest is a safety margin before the lock can expire.</summary>
    public const double TickBudgetShare = 0.8;

    /// <summary>After this many ticks in a row with the lock held by someone else, one Warning is logged (once per streak).</summary>
    public const int HeldWarningAfterTicks = 3;

    private int _heldInARow;
    private bool _lockServiceFailing;

    /// <summary>
    /// One look at the clock: send every reminder that is due now. Public so tests can run a single tick.
    /// Returns how many reminders were sent and how many doses or patients failed (also skipped bad data).
    ///
    /// The whole tick runs only while the lock is held, and for at most <see cref="TickBudgetShare"/> of its time to live, so a slow
    /// Meta call cannot outlive the lock. When the budget ends the tick stops at the next database call (a send already started
    /// is not interrupted, the Meta client has its own 10 s timeout); doses not handled yet stay Pending with reminders_sent 0 and
    /// the next tick handles them while they are still inside the 10 minute grace window.
    /// </summary>
    public async Task<TickResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        IAsyncDisposable? handle;
        var lockTimeToLive = TimeSpan.FromSeconds(options.Value.LockSeconds);
        try
        {
            handle = await schedulerLock.TryAcquireAsync(lockTimeToLive, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fail-open (ADR 003): when the lock service cannot be asked, the tick still runs. A missed medicine reminder is worse
            // than a possible duplicate WhatsApp message (the unique index on dose_events only prevents a duplicate dose ROW).
            // First failure Warning, repeated failures Debug (no warning every 30 s during an outage).
            if (!_lockServiceFailing)
                logger.LogWarning("Scheduler lock unavailable, running the tick without it: {ErrorType}", ex.GetType().Name);
            else
                logger.LogDebug("Scheduler lock still unavailable: {ErrorType}", ex.GetType().Name);
            _lockServiceFailing = true;
            _heldInARow = 0;
            return await RunTickAsync(cancellationToken);
        }

        if (_lockServiceFailing)
        {
            _lockServiceFailing = false;
            logger.LogInformation("Scheduler lock is available again");
        }

        if (handle is null)
        {
            // Another instance runs this tick. Normal with several instances, so Debug. One Warning when it lasts: after a restart
            // or a SET that timed out, our own old lock may stay until its time to live ends (about two ticks).
            _heldInARow++;
            if (_heldInARow == HeldWarningAfterTicks)
                logger.LogWarning("Scheduler lock held by another instance for {Ticks} ticks in a row", _heldInARow);
            else
                logger.LogDebug("Scheduler tick skipped: another instance holds the lock");
            return new TickResult(0, 0);
        }

        _heldInARow = 0;
        try
        {
            var budget = TimeSpan.FromTicks((long)(lockTimeToLive.Ticks * TickBudgetShare));
            using var budgetSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var budgetTimer = clock.CreateTimer(_ => budgetSource.Cancel(), null, budget, Timeout.InfiniteTimeSpan);
            try
            {
                return await RunTickAsync(budgetSource.Token);
            }
            catch (OperationCanceledException) when (budgetSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Reminder tick cut after {Seconds} s (lock budget); unfinished doses are retried at the next tick",
                    (int)budget.TotalSeconds);
                return new TickResult(0, 1);
            }
        }
        finally
        {
            await handle.DisposeAsync(); // released even when the tick throws
        }
    }

    private async Task<TickResult> RunTickAsync(CancellationToken cancellationToken)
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
            total += await RemindPatientAsync(scope.ServiceProvider, patient, schedulesByPatient[patient.Id], now, cancellationToken);
            total += await EscalatePatientAsync(scope.ServiceProvider, patient, cancellationToken);
        }

        // Welcomes come LAST: all dose work of this tick is already done, so a slow welcome can never delay a reminder.
        // At most MaxWelcomesPerTick patients per tick, so a slow sender cannot hold the tick for long either.
        foreach (var patient in patients.Where(NeedsWelcome).Take(MaxWelcomesPerTick))
        {
            total += await WelcomePatientAsync(scope.ServiceProvider, patient, cancellationToken);
        }

        if (total.Sent > 0)
            logger.LogInformation("Reminder tick: {Count} reminders sent", total.Sent);
        if (total.Missed > 0)
            logger.LogInformation("Reminder tick: {Count} doses marked missed", total.Missed);
        if (total.Failed > 0)
            logger.LogWarning("Reminder tick: {Count} failures", total.Failed);

        return total;
    }

    /// <summary>
    /// Sends the welcome_consent template once to a new patient (active, not opted out, not yet welcomed, fewer than
    /// <see cref="DoseEventStore.MaxWelcomeAttempts"/> tries). Runs AFTER all dose reminders and follow-ups of the tick and
    /// for at most <see cref="MaxWelcomesPerTick"/> patients, so it can never delay a reminder, neither by an error nor by
    /// time (the Meta call also has a 10 second timeout). Every error stays in here, is logged (patient id and error type
    /// only) and counted as one failure. A failed send is tried again on a later tick until the cap. The template is built
    /// first (a name that can never be valid ends the welcome for good, without burning attempts), then the attempt is
    /// claimed in the database BEFORE sending, so two runs at the same moment cannot both send. If the app dies between
    /// send and mark, the next tick may send once more (a double welcome is safer than none); the cap still ends it.
    /// </summary>
    private async Task<TickResult> WelcomePatientAsync(IServiceProvider services, PatientRow patient, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<DoseEventStore>();
        try
        {
            TemplateMessage template;
            try
            {
                template = services.GetRequiredService<WhatsappTemplates>().Welcome(patient.Name);
            }
            catch (ArgumentException)
            {
                // Empty or too long name: it will never work, so stop for good (no 5 useless attempts).
                logger.LogError("Welcome skipped for good, the patient name is not usable: patient {PatientId}", patient.Id);
                await store.SkipWelcomeAsync(patient.Id, cancellationToken);
                return new TickResult(0, 1);
            }

            if (!await store.ClaimWelcomeAttemptAsync(patient.Id, patient.WelcomeAttempts, cancellationToken)) return new TickResult(0, 0);
            await services.GetRequiredService<IWhatsappSender>().SendTemplateAsync(patient.WhatsappNumber, template);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Welcome failed for patient {PatientId}: {ErrorType}", patient.Id, ex.GetType().Name);
            return new TickResult(0, 1);
        }

        // The message is out. A failure from here on is a database problem, not a send problem.
        try
        {
            await store.MarkWelcomedAsync(patient.Id, CancellationToken.None); // see above
            logger.LogInformation("Welcome sent: patient {PatientId}", patient.Id);
            return new TickResult(0, 0);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Welcome sent but not recorded for patient {PatientId}: {ErrorType}", patient.Id, ex.GetType().Name);
            return new TickResult(0, 1);
        }
    }

    /// <summary>The most patients that get a welcome in one tick. The rest wait for the next tick.</summary>
    public const int MaxWelcomesPerTick = 5;

    private static bool NeedsWelcome(PatientRow patient) =>
        patient.WelcomedAt is null && patient.WelcomeAttempts < DoseEventStore.MaxWelcomeAttempts;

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
                    await store.MarkReminderSentAsync(dose.Id, CancellationToken.None); // after a send never cut by the tick budget: else the next tick would send again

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

    /// <summary>
    /// The follow-up for one patient who did not answer (only active, not opted-out patients get here):
    /// 1. one reminder and no answer for SecondReminderAfterMinutes: send the second reminder once (reminders_sent = 2);
    /// 2. two reminders and no answer for MissedAfterSecondMinutes: mark the dose Missed and write the DoseMissed event.
    /// Does not need the schedule or the time zone: everything comes from the dose row.
    /// A failing dose is counted and logged (ids and error type only); the next dose still gets its turn.
    /// </summary>
    private async Task<TickResult> EscalatePatientAsync(IServiceProvider services, PatientRow patient, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<DoseEventStore>();
        var sender = services.GetRequiredService<IWhatsappSender>();
        var templates = services.GetRequiredService<WhatsappTemplates>();
        var timers = options.Value;

        var result = new TickResult(0, 0);
        try
        {
            foreach (var dose in await store.FindDosesForSecondReminderAsync(patient.Id, timers.SecondReminderAfterMinutes, cancellationToken))
            {
                try
                {
                    var template = templates.DoseReminder(patient.Name, dose.Medicines);
                    await sender.SendTemplateAsync(patient.WhatsappNumber, template);
                    await store.MarkSecondReminderSentAsync(dose.Id, CancellationToken.None); // see above

                    logger.LogInformation("Second dose reminder sent: dose {DoseId}", dose.Id);
                    result += new TickResult(1, 0);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError("Second reminder failed for patient {PatientId}, dose {DoseId}: {ErrorType}",
                        patient.Id, dose.Id, ex.GetType().Name);
                    result += new TickResult(0, 1);
                }
            }

            foreach (var dose in await store.FindDosesToMarkMissedAsync(patient.Id, timers.SecondReminderAfterMinutes, timers.MissedAfterSecondMinutes, cancellationToken))
            {
                try
                {
                    if (!await store.MarkMissedAsync(dose, cancellationToken)) continue;

                    logger.LogInformation("Dose marked missed: dose {DoseId}", dose.Id);
                    result += new TickResult(0, 0, 1);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError("Marking dose missed failed for patient {PatientId}, dose {DoseId}: {ErrorType}",
                        patient.Id, dose.Id, ex.GetType().Name);
                    result += new TickResult(0, 1);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Escalation failed for patient {PatientId}: {ErrorType}", patient.Id, ex.GetType().Name);
            result += new TickResult(0, 1);
        }

        return result;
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
