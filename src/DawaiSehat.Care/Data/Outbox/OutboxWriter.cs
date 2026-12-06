using System.Text.Json;
using DawaiSehat.Contracts;

namespace DawaiSehat.Care.Data.Outbox;

/// <summary>
/// Adds an outbox row to the DbContext. It does NOT save: the caller saves it together with the business change,
/// in one SaveChangesAsync (one transaction).
/// </summary>
public static class OutboxWriter
{
    // Web defaults = camelCase names, the usual shape for JSON events.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Add(CareDbContext db, PatientRegistered evt) =>
        Add(db, Topics.Patients, evt.PatientId, evt.EventId, evt.OccurredAt, evt);

    public static void Add(CareDbContext db, MedicationScheduleChanged evt) =>
        Add(db, Topics.Medications, evt.PatientId, evt.EventId, evt.OccurredAt, evt);

    private static void Add<T>(CareDbContext db, string topic, Guid patientId, Guid eventId, DateTimeOffset at, T evt) =>
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = eventId,
            Topic = topic,
            Key = patientId.ToString(),
            Type = typeof(T).Name,
            Payload = JsonSerializer.Serialize(evt, Json),
            CreatedAt = at,
        });
}
