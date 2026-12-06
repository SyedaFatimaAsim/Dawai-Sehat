namespace DawaiSehat.Contracts;

/// <summary>
/// A caregiver added a patient (topic <see cref="Topics.Patients"/>, key = patient id).
/// EventId is unique per event: the reader remembers it and skips a second delivery of the same event.
/// There is deliberately no caregiver id here: the Reminder service does not need it.
/// </summary>
public record PatientRegistered(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PatientId,
    string Name,
    string WhatsappNumber,
    string Language,
    string TimeZone,
    bool IsActive);
