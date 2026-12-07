using DawaiSehat.Contracts;
using DawaiSehat.Reminder.Data;
using DawaiSehat.Reminder.Features.SyncSchedules;
using DawaiSehat.Reminder.Tests.Messaging;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static DawaiSehat.Reminder.Tests.SyncSchedules.Events;

namespace DawaiSehat.Reminder.Tests.SyncSchedules;

// Test plan: RM-10, RM-11, RM-14, RM-17. Fast tests: an unreadable message is rejected BEFORE the database is touched,
// so the connection string below is never used (nothing listens there).
public class ScheduleEventHandlerUnreadableTests
{
    private const string UnusedConnectionString = "Host=localhost;Port=1;Database=unused;Username=x;Password=x;Timeout=1";

    private static ServiceProvider BuildProvider(FakeEventConsumer consumer)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContext<ReminderDbContext>(o => o.UseNpgsql(UnusedConnectionString));
        services.AddScoped<ScheduleEventHandler>();
        services.AddSingleton<IEventConsumer>(consumer);
        return services.BuildServiceProvider();
    }

    private static async Task<HandleResult> Handle(string topic, string payload)
    {
        using var provider = BuildProvider(new FakeEventConsumer());
        using var scope = provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ScheduleEventHandler>()
            .HandleAsync(topic, payload, CancellationToken.None);
    }

    public static TheoryData<string, string> BadMessages => new()
    {
        { Topics.Medications, "this is not json" },
        { Topics.Medications, "" },
        { Topics.Medications, "null" },
        { Topics.Medications, "{}" },
        { Topics.Patients, "{\"eventId\":\"00000000-0000-0000-0000-000000000000\"}" },
        { Topics.Patients, "[1,2,3]" },
        { "some.other.topic", "{}" },
        // valid shape, but the time is not "HH:mm"
        { Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Panadol", "8am"))) },
        { Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Panadol", "25:00"))) },
        // valid shape, but a weekday outside 1..7
        { Topics.Medications, Serialize(Schedule(PatientA, T0, new MedicationSnapshot(
            Guid.NewGuid(), "Panadol", null, 1m, "AnyTime", new DateOnly(2026, 12, 1), null, [new ScheduleSnapshot("08:00", [0])]))) },
        // patient event without a number
        { Topics.Patients, Serialize(Patient(PatientA, T0, number: "")) },
    };

    // Text that cannot fit its column, or has a NUL character: the database would refuse it for ever.
    public static TheoryData<string, string> TooLongOrNulMessages => new()
    {
        { Topics.Patients, Serialize(Patient(PatientA, T0, name: new string('x', FieldLimits.PatientName + 1))) },
        { Topics.Patients, Serialize(Patient(PatientA, T0, name: "Pati\0ent")) },
        { Topics.Patients, Serialize(Patient(PatientA, T0, number: new string('9', FieldLimits.WhatsappNumber + 1))) },
        { Topics.Patients, Serialize(Patient(PatientA, T0) with { Language = new string('u', FieldLimits.Language + 1) }) },
        { Topics.Patients, Serialize(Patient(PatientA, T0) with { TimeZone = new string('z', FieldLimits.TimeZone + 1) }) },
        { Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine(new string('m', FieldLimits.MedicationName + 1), "08:00"))) },
        { Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Pana\0dol", "08:00"))) },
        { Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Panadol", "08:00") with { Strength = new string('5', FieldLimits.Strength + 1) })) },
        { Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Panadol", "08:00") with { Instructions = new string('i', FieldLimits.Instructions + 1) })) },
        { Topics.Medications, Serialize(Schedule(PatientA, T0, Medicine("Panadol", "08:00") with { Instructions = "After\0Food" })) },
    };

    [Theory] // RM-10
    [MemberData(nameof(BadMessages))]
    public async Task Handle_UnreadableMessage_IsReportedAsUnreadable(string topic, string payload) =>
        (await Handle(topic, payload)).Should().Be(HandleResult.Unreadable);

    [Theory] // RM-17
    [MemberData(nameof(TooLongOrNulMessages))]
    public async Task Handle_TooLongOrNulText_IsReportedAsUnreadable(string topic, string payload) =>
        (await Handle(topic, payload)).Should().Be(HandleResult.Unreadable);

    [Fact] // RM-11
    public async Task Service_UnreadableMessage_IsSkippedAndCommittedAndLogsOnlyItsPosition()
    {
        var consumer = new FakeEventConsumer();
        using var provider = BuildProvider(consumer);
        var logger = new CapturingLogger<ScheduleSyncService>();
        var service = new ScheduleSyncService(provider.GetRequiredService<IServiceScopeFactory>(), consumer, logger);
        var message = Message(Topics.Patients, "{\"name\":\"Secretname\",\"whatsappNumber\":\"920000000777\" broken", offset: 42);

        var finished = await service.ProcessOnceAsync(message, CancellationToken.None);

        finished.Should().BeTrue();
        consumer.Committed.Should().ContainSingle().Which.Offset.Should().Be(42);
        logger.AllText.Should().Contain("42").And.Contain(Topics.Patients);
        logger.AllText.Should().NotContain("Secretname").And.NotContain("920000000777");
    }

    [Fact] // RM-14
    public void AddScheduleSync_WithoutKafkaSetting_StaysOff()
    {
        var services = new ServiceCollection();

        var on = services.AddScheduleSync(new ConfigurationBuilder().Build());

        on.Should().BeFalse();
        services.Should().NotContain(d => d.ServiceType == typeof(IEventConsumer));
        services.Should().NotContain(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
        services.Should().Contain(d => d.ServiceType == typeof(ScheduleEventHandler));
    }

    [Fact] // RM-14
    public void AddScheduleSync_WithKafkaSetting_RegistersTheConsumerAndTheReader()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:kafka"] = "localhost:9092" })
            .Build();

        var on = services.AddScheduleSync(config);

        on.Should().BeTrue();
        services.Should().Contain(d => d.ServiceType == typeof(IEventConsumer)); // registered only: the test never builds it, so no broker is contacted
        services.Should().Contain(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
    }
}
