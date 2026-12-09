namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>Bound to the "Reminder" configuration section (environment variable Reminder__TickSeconds).</summary>
public class ReminderSchedulerOptions
{
    /// <summary>How often the scheduler looks for due doses. The grace window is 10 minutes, so 30 seconds is plenty.</summary>
    public int TickSeconds { get; set; } = 30;

    /// <summary>Minutes after the first reminder with no answer before the one second reminder is sent. Short values are for demos.</summary>
    public int SecondReminderAfterMinutes { get; set; } = 30;

    /// <summary>Minutes after the second reminder with no answer before the dose is marked Missed (and the caregiver event is written).</summary>
    public int MissedAfterSecondMinutes { get; set; } = 30;
}
