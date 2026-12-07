namespace DawaiSehat.Reminder.Features.SendReminders;

/// <summary>Bound to the "Reminder" configuration section (environment variable Reminder__TickSeconds).</summary>
public class ReminderSchedulerOptions
{
    /// <summary>How often the scheduler looks for due doses. The grace window is 10 minutes, so 30 seconds is plenty.</summary>
    public int TickSeconds { get; set; } = 30;
}
