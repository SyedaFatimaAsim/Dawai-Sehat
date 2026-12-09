namespace DawaiSehat.Contracts;

/// <summary>
/// A patient did not answer two reminders, so the dose was marked Missed (topic <see cref="Topics.Doses"/>, key = patient id).
/// One event per dose. It holds ids, a time and the medicine text only: the reader finds the caregiver through the patient id.
/// </summary>
/// <param name="ScheduledAt">When the dose was due, UTC.</param>
/// <param name="Medicines">The medicines of the dose on one line, for example "Panadol 500mg, Brufen".</param>
public record DoseMissed(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PatientId,
    Guid DoseId,
    DateTimeOffset ScheduledAt,
    string Medicines);
