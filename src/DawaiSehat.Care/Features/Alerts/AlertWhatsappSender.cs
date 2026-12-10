using System.Globalization;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Messaging;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Alerts;

/// <summary>
/// Sends the WhatsApp message of ONE saved alert. Used twice: right after the alert is saved (the first try) and by
/// <see cref="AlertRetryService"/> (the retries).
///
/// Each try is "claimed" first: one UPDATE raises whatsapp_attempts by 1, but only when the counter still has the value
/// we read. If two ticks (or the first try and a retry) overlap on one instance, only one of them wins the claim and
/// sends, so the caregiver does not get two messages. (Several Care instances would also be safe this way, but only one
/// is planned.) The claim also counts the try, so a crash during the send still uses up an attempt.
///
/// Logs ids, the attempt number and the error type only: never names, numbers, medicines or message text.
/// </summary>
public sealed class AlertWhatsappSender(
    CareDbContext db, WhatsappTemplates templates, IWhatsappSender sender, TimeProvider clock, ILogger<AlertWhatsappSender> logger)
{
    private const string FallbackCaregiverName = "Caregiver";
    private const string FallbackPatientName = "Patient";

    /// <summary>Returns true when the message was sent. Never throws for a send problem: it is logged and the alert stays.</summary>
    public async Task<bool> TrySendAsync(Guid alertId, CancellationToken cancellationToken)
    {
        try
        {
            return await SendCoreAsync(alertId, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Alert {AlertId}: WhatsApp message not sent ({Reason}). The alert stays on the dashboard.",
                alertId, e.GetType().Name);
            return false;
        }
    }

    private async Task<bool> SendCoreAsync(Guid alertId, CancellationToken cancellationToken)
    {
        var row = await (
            from a in db.CaregiverAlerts.AsNoTracking()
            join p in db.Patients on a.PatientId equals p.Id
            join c in db.Users on a.CaregiverId equals c.Id
            where a.Id == alertId
            select new
            {
                Alert = a, PatientName = p.Name, p.TimeZone, CaregiverName = c.Name, c.WhatsappNumber,
            }).SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            logger.LogWarning("Alert {AlertId}: patient or caregiver not found; WhatsApp not sent.", alertId);
            return false;
        }

        var alert = row.Alert;
        if (alert.WhatsappSentAt is not null || alert.WhatsappAttempts >= CaregiverAlert.MaxWhatsappAttempts) return false;

        if (string.IsNullOrWhiteSpace(row.WhatsappNumber))
        {
            // Nobody to write to, and retrying cannot help: put the counter at the cap so the retry job leaves it alone.
            await db.CaregiverAlerts.Where(a => a.Id == alertId && a.WhatsappSentAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.WhatsappAttempts, CaregiverAlert.MaxWhatsappAttempts), cancellationToken);
            logger.LogWarning("Alert {AlertId}: caregiver {CaregiverId} has no number; WhatsApp not sent and not retried.",
                alertId, alert.CaregiverId);
            return false;
        }

        // The claim: only the caller that still sees the old counter value gets to send this try.
        var seen = alert.WhatsappAttempts;
        var claimed = await db.CaregiverAlerts
            .Where(a => a.Id == alertId && a.WhatsappSentAt == null && a.WhatsappAttempts == seen)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.WhatsappAttempts, seen + 1), cancellationToken);
        if (claimed == 0) return false; // someone else is sending this one

        try
        {
            var template = BuildTemplate(alert, row.CaregiverName, row.PatientName, row.TimeZone);
            await sender.SendTemplateAsync(row.WhatsappNumber, template, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Alert {AlertId}: WhatsApp message not sent, try {Attempt} of {Max} ({Reason}).",
                alertId, seen + 1, CaregiverAlert.MaxWhatsappAttempts, e.GetType().Name);
            return false;
        }

        var sentAt = clock.GetUtcNow();
        await db.CaregiverAlerts.Where(a => a.Id == alertId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.WhatsappSentAt, sentAt), cancellationToken);
        logger.LogInformation("Alert {AlertId}: WhatsApp message sent (try {Attempt}).", alertId, seen + 1);
        return true;
    }

    private TemplateMessage BuildTemplate(CaregiverAlert alert, string caregiverName, string patientName, string timeZone)
    {
        // A name Meta would refuse (empty, too long) must not cost the caregiver the alert: use a fixed word instead.
        var caregiver = NameOrFallback(caregiverName, FallbackCaregiverName);
        var patient = NameOrFallback(patientName, FallbackPatientName);

        return alert.Type == AlertType.Missed
            ? templates.MissedDose(caregiver, patient, alert.Medicines!, FormatLocalTime(alert.ScheduledAt!.Value, timeZone))
            : templates.UnwellAlert(caregiver, patient);
    }

    private static string NameOrFallback(string name, string fallback)
    {
        try
        {
            WhatsappTemplates.Sanitise(name);
            return name;
        }
        catch (ArgumentException)
        {
            return fallback;
        }
    }

    /// <summary>
    /// The dose time as HH:mm in the patient's time zone. An unknown zone falls back to the default zone (Asia/Karachi,
    /// where all patients are), because a time the caregiver can read at once beats a UTC time they would have to convert.
    /// </summary>
    public static string FormatLocalTime(DateTimeOffset utc, string timeZoneId)
    {
        foreach (var id in new[] { timeZoneId, Patient.DefaultTimeZone })
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                return TimeZoneInfo.ConvertTime(utc, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
            }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // try the next one
            }
        }

        // Care refuses to start when Asia/Karachi is missing, so this is only a last safety net.
        return utc.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";
    }
}
