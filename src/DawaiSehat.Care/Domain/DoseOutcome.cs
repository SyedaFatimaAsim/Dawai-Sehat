namespace DawaiSehat.Care.Domain;

/// <summary>
/// What Care knows about one dose of a patient, taken from the Reminder events. A dose with no row here is not decided yet:
/// the "today" screen shows it as Upcoming or Waiting, depending on the clock.
/// Stored as text (check constraint in the database), like <see cref="AlertType"/>.
/// </summary>
public static class DoseOutcome
{
    public const string Taken = "Taken";
    public const string Missed = "Missed";
}
