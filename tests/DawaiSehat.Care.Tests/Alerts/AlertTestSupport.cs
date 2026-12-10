using System.Text.Json;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Alerts;
using DawaiSehat.Care.Messaging;
using DawaiSehat.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Tests.Alerts;

/// <summary>A sender that sends nothing: remembers the calls, and can be told to fail.</summary>
public sealed class RecordingWhatsappSender : IWhatsappSender
{
    public List<(string PhoneNumber, TemplateMessage Template)> Sent { get; } = [];

    public Exception? Failure { get; set; }

    /// <summary>How many times the sender was called (also the calls that failed).</summary>
    public int Calls;

    /// <summary>Makes a send slow, to test two overlapping runs.</summary>
    public TimeSpan Delay { get; set; }

    public async Task SendTemplateAsync(string phoneNumber, TemplateMessage template, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken);
        if (Failure is not null) throw Failure;
        lock (Sent) Sent.Add((phoneNumber, template));
    }
}

/// <summary>A consumer without Kafka: hands out the queued messages, remembers what was committed.</summary>
public sealed class FakeEventConsumer : IEventConsumer
{
    private readonly Queue<ConsumedMessage> _queue = new();

    public List<string> SubscribedTopics { get; } = [];

    public List<ConsumedMessage> Committed { get; } = [];

    public void Enqueue(ConsumedMessage message) => _queue.Enqueue(message);

    public void Subscribe(IEnumerable<string> topics) => SubscribedTopics.AddRange(topics);

    public ConsumedMessage? Consume(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_queue.TryDequeue(out var message)) return message;

        Thread.Sleep(10); // nothing waiting: behave like a poll that timed out
        return null;
    }

    public void Commit(ConsumedMessage message) => Committed.Add(message);
}

public sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly object _lock = new();
    private readonly List<(LogLevel Level, string Text)> _entries = [];

    public string AllText
    {
        get { lock (_lock) return string.Join("\n", _entries.Select(e => e.Text)); }
    }

    public string TextAt(LogLevel level)
    {
        lock (_lock) return string.Join("\n", _entries.Where(e => e.Level == level).Select(e => e.Text));
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var line = formatter(state, exception);
        lock (_lock) _entries.Add((logLevel, line));
    }
}

/// <summary>Everything an alert test needs: a real database, a recording sender, one caregiver and one patient (fake data).</summary>
public sealed class AlertWorld : IDisposable
{
    public const string CaregiverName = "Secretcaregiver";
    public const string PatientName = "Secretpatient";
    public const string CaregiverNumber = "920000000001";
    public static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ServiceProvider _provider;

    public RecordingWhatsappSender Sender { get; } = new();
    public CapturingLogger<AlertEventHandler> HandlerLog { get; } = new();
    public CapturingLogger<AlertConsumerService> ServiceLog { get; } = new();
    public CapturingLogger<AlertWhatsappSender> SenderLog { get; } = new();
    public CapturingLogger<AlertRetryService> RetryLog { get; } = new();
    public FixedClock Clock { get; } = new(Now);

    /// <summary>Every log line of every alert class together (for "never logs private data" checks).</summary>
    public string AllLogs => string.Join("\n", HandlerLog.AllText, SenderLog.AllText, ServiceLog.AllText, RetryLog.AllText);
    public string ConnectionString { get; }
    public Guid CaregiverId { get; } = Guid.NewGuid();
    public Guid PatientId { get; } = Guid.NewGuid();

    public AlertWorld(string connectionString)
    {
        ConnectionString = connectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddDbContext<CareDbContext>(o => o.UseNpgsql(connectionString));
        services.AddSingleton<IOptions<WhatsappOptions>>(Options.Create(new WhatsappOptions { TemplateLanguage = "en" }));
        services.AddSingleton<WhatsappTemplates>();
        services.AddSingleton<IWhatsappSender>(Sender);
        services.AddSingleton<ILogger<AlertEventHandler>>(HandlerLog);
        services.AddSingleton<ILogger<AlertWhatsappSender>>(SenderLog);
        services.AddSingleton<IOptions<AlertOptions>>(Options.Create(new AlertOptions()));
        services.AddScoped<AlertWhatsappSender>();
        services.AddScoped<AlertEventHandler>();
        _provider = services.BuildServiceProvider();
    }

    public IServiceScopeFactory ScopeFactory => _provider.GetRequiredService<IServiceScopeFactory>();

    public AlertConsumerService NewService(IEventConsumer consumer) => new(ScopeFactory, consumer, ServiceLog);

    public AlertRetryService NewRetryService() => new(ScopeFactory, Clock, _provider.GetRequiredService<IOptions<AlertOptions>>(), RetryLog);

    public CareDbContext NewDb() => new(new DbContextOptionsBuilder<CareDbContext>().UseNpgsql(ConnectionString).Options);

    /// <summary>Saves the caregiver and the patient (needs a migrated database).</summary>
    public async Task SeedAsync(string timeZone = "Asia/Karachi", string caregiverNumber = CaregiverNumber,
        string caregiverName = CaregiverName, string patientName = PatientName)
    {
        await using var db = NewDb();
        var email = $"{CaregiverId:N}@example.test";
        db.Users.Add(new Caregiver
        {
            Id = CaregiverId, UserName = email, NormalizedUserName = email.ToUpperInvariant(),
            Email = email, NormalizedEmail = email.ToUpperInvariant(),
            Name = caregiverName, WhatsappNumber = caregiverNumber, SecurityStamp = Guid.NewGuid().ToString(),
        });
        db.Patients.Add(new Patient
        {
            Id = PatientId, CaregiverId = CaregiverId, Name = patientName, WhatsappNumber = "92" + Random.Shared.NextInt64(1_000_000_000, 9_999_999_999),
            Language = "ur", TimeZone = timeZone, IsActive = true, CreatedAt = Now,
        });
        await db.SaveChangesAsync();
    }


    public static string Missed(Guid patientId, Guid? eventId = null, string medicines = "Panadol 500mg, Brufen",
        DateTimeOffset? scheduledAt = null) =>
        JsonSerializer.Serialize(new DoseMissed(eventId ?? Guid.NewGuid(), Now, patientId, Guid.NewGuid(),
            scheduledAt ?? new DateTimeOffset(2026, 12, 7, 8, 0, 0, TimeSpan.Zero), medicines), Json);

    public static string Unwell(Guid patientId, Guid? eventId = null) =>
        JsonSerializer.Serialize(new PatientUnwell(eventId ?? Guid.NewGuid(), Now, patientId), Json);

    public static ConsumedMessage Message(string eventType, string payload, long offset = 1) =>
        new(Topics.Doses, 0, offset, payload, eventType);

    public void Dispose() => _provider.Dispose();
}
