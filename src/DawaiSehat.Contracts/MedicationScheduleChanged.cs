namespace DawaiSehat.Contracts;

/// <summary>
/// A medicine was added or deleted (topic <see cref="Topics.Medications"/>, key = patient id).
/// Snapshot style: it carries ALL of the patient's current medicines, not only what changed. The reader replaces
/// everything it knows about this patient, so a lost or late event is repaired by the next one.
/// An empty list means the patient has no medicines any more.
/// </summary>
public record MedicationScheduleChanged(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PatientId,
    IReadOnlyList<MedicationSnapshot> Medications);

public record MedicationSnapshot(
    Guid MedicationId,
    string Name,
    string? Strength,
    decimal DoseQuantity,
    string Instructions,
    DateOnly StartDate,
    DateOnly? EndDate,
    IReadOnlyList<ScheduleSnapshot> Schedules);

/// <param name="Time">Local wall-clock time in the patient's time zone, "HH:mm" (not UTC).</param>
/// <param name="DaysOfWeek">1 = Monday ... 7 = Sunday.</param>
public record ScheduleSnapshot(string Time, IReadOnlyList<int> DaysOfWeek);
