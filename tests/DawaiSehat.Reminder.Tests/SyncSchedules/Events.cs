using System.Text.Json;
using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Features.SyncSchedules;

namespace DawaiSehat.Reminder.Tests.SyncSchedules;

/// <summary>Builds events and their JSON the way Care sends them. Placeholder data only.</summary>
public static class Events
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    public static readonly Guid PatientA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    public static readonly Guid PatientB = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Serialize<T>(T evt) => JsonSerializer.Serialize(evt, Json);

    public static PatientRegistered Patient(Guid patientId, DateTimeOffset at, string name = "Patient Test",
        string number = "920000000001", bool isActive = true) =>
        new(Guid.NewGuid(), at, patientId, name, number, "ur", "Asia/Karachi", isActive);

    /// <summary>One medicine with the given local times, every day.</summary>
    public static MedicationSnapshot Medicine(string name, params string[] times) =>
        new(Guid.NewGuid(), name, "500mg", 1m, "AfterFood", new DateOnly(2026, 12, 1), null,
            times.Select(t => new ScheduleSnapshot(t, [1, 2, 3, 4, 5, 6, 7])).ToList());

    public static MedicationScheduleChanged Schedule(Guid patientId, DateTimeOffset at, params MedicationSnapshot[] medicines) =>
        new(Guid.NewGuid(), at, patientId, medicines);

    public static ConsumedMessage Message(string topic, string payload, long offset = 0) =>
        new(topic, 0, offset, payload);
}
