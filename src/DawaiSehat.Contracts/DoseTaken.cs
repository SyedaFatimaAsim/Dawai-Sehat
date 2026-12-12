namespace DawaiSehat.Contracts;

/// <summary>
/// A patient answered a reminder and the dose moved from Pending to Taken (topic <see cref="Topics.Doses"/>, key = patient id).
/// One event per dose. Care uses it for "today's status"; it triggers no WhatsApp message.
/// </summary>
/// <param name="ScheduledAt">When the dose was due, UTC. Together with the patient id it identifies the dose in Care.</param>
/// <param name="TakenAt">When the patient said they took it (the time of the reply), UTC.</param>
public record DoseTaken(
    Guid EventId,
    DateTimeOffset OccurredAt,
    Guid PatientId,
    Guid DoseId,
    DateTimeOffset ScheduledAt,
    DateTimeOffset TakenAt);
