namespace DawaiSehat.Contracts;

/// <summary>
/// A patient wrote that they feel unwell (topic <see cref="Topics.Doses"/>, key = patient id).
/// It carries no message text and no dose id: the alert is about the patient, even when no dose was pending.
/// </summary>
public record PatientUnwell(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PatientId);
