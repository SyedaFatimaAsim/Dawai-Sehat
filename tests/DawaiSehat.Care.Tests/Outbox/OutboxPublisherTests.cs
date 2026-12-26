using DawaiSehat.Care.Data;
using DawaiSehat.Care.Data.Outbox;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DawaiSehat.Care.Tests.Outbox;

// Test plan: CA-58 to CA-61 and CA-148, CA-149 (CA-62 is in OutboxRegistrationTests). The publisher is tested with a fake producer: no Kafka is needed. The outbox rows
// are real (PostgreSQL via Testcontainers, Docker must be running).
[Collection("postgres")]
[Trait("Category", "Integration")]
public sealed class OutboxPublisherTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private const string SecretPayload = "{\"name\":\"Secret Patient Name\"}";

    private string _connectionString = null!;
    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await postgres.CreateMigratedDatabaseAsync();
        _services = new ServiceCollection()
            .AddDbContext<CareDbContext>(o => o.UseNpgsql(_connectionString))
            .BuildServiceProvider();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    private OutboxPublisher CreatePublisher(IEventProducer producer, ILogger<OutboxPublisher>? logger = null) =>
        new(_services.GetRequiredService<IServiceScopeFactory>(), producer, new FixedClock(Now),
            logger ?? new ListLogger<OutboxPublisher>());

    private async Task<List<Guid>> AddRows(int count, string payload = SecretPayload)
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            db.OutboxMessages.Add(new OutboxMessage
            {
                Id = id, Topic = "care.patients", Key = $"key-{i}", Type = "PatientRegistered", Payload = payload,
                CreatedAt = Now.AddSeconds(-1000 + i), // i = 0 is the oldest
            });
        }
        await db.SaveChangesAsync();
        return ids;
    }

    private async Task<Dictionary<Guid, OutboxMessage>> Rows()
    {
        await using var db = PostgresFixture.CreateContext(_connectionString);
        return await db.OutboxMessages.AsNoTracking().ToDictionaryAsync(m => m.Id);
    }

    [Fact] // CA-58
    public async Task PublishBatch_Success_SendsOldestFirstAndMarksSent()
    {
        var ids = await AddRows(3);
        var producer = new FakeProducer();

        await CreatePublisher(producer).PublishBatchAsync(CancellationToken.None);

        producer.Sent.Select(s => s.Key).Should().Equal("key-0", "key-1", "key-2");
        producer.Sent[0].Topic.Should().Be("care.patients");
        producer.Sent[0].Type.Should().Be("PatientRegistered");
        var rows = await Rows();
        rows.Values.Should().OnlyContain(r => r.SentAt == Now && r.Attempts == 1);
        rows.Keys.Should().BeEquivalentTo(ids);
    }

    [Fact] // CA-58
    public async Task PublishBatch_SecondPoll_DoesNotSendTheSameRowsAgain()
    {
        await AddRows(2);
        var producer = new FakeProducer();
        var publisher = CreatePublisher(producer);

        await publisher.PublishBatchAsync(CancellationToken.None);
        await publisher.PublishBatchAsync(CancellationToken.None);

        producer.Sent.Should().HaveCount(2);
        (await Rows()).Values.Should().OnlyContain(r => r.Attempts == 1);
    }

    [Fact] // CA-59
    public async Task PublishBatch_ProducerFails_KeepsRowUnsentCountsAttemptAndStopsTheBatch()
    {
        var ids = await AddRows(2);
        var producer = new FakeProducer { Fail = true };

        var result = await CreatePublisher(producer).PublishBatchAsync(CancellationToken.None);

        result.Should().BeFalse();
        var rows = await Rows();
        rows[ids[0]].SentAt.Should().BeNull();
        rows[ids[0]].Attempts.Should().Be(1);
        // The second row was not tried: sending it first would break the order.
        rows[ids[1]].SentAt.Should().BeNull();
        rows[ids[1]].Attempts.Should().Be(0);
        producer.Calls.Should().Be(1);
    }

    [Fact] // CA-59
    public async Task PublishBatch_AfterAFailure_TheNextPollSendsTheRowAndCountsAgain()
    {
        var ids = await AddRows(2);
        var producer = new FakeProducer { Fail = true };
        var publisher = CreatePublisher(producer);
        await publisher.PublishBatchAsync(CancellationToken.None);

        producer.Fail = false;
        await publisher.PublishBatchAsync(CancellationToken.None);

        var rows = await Rows();
        rows[ids[0]].Should().Match<OutboxMessage>(r => r.SentAt == Now && r.Attempts == 2);
        rows[ids[1]].Should().Match<OutboxMessage>(r => r.SentAt == Now && r.Attempts == 1);
        producer.Sent.Select(s => s.Key).Should().Equal("key-0", "key-1");
    }

    [Fact] // CA-60
    public async Task PublishBatch_MoreRowsThanTheBatchSize_SendsOneBatchAndSaysMoreAreWaiting()
    {
        await AddRows(OutboxPublisher.BatchSize + 5);
        var producer = new FakeProducer();
        var publisher = CreatePublisher(producer);

        var firstHasMore = await publisher.PublishBatchAsync(CancellationToken.None);
        producer.Sent.Should().HaveCount(OutboxPublisher.BatchSize);
        var secondHasMore = await publisher.PublishBatchAsync(CancellationToken.None);

        firstHasMore.Should().BeTrue();
        secondHasMore.Should().BeFalse();
        producer.Sent.Should().HaveCount(OutboxPublisher.BatchSize + 5);
    }

    [Fact] // CA-61
    public async Task PublishBatch_Logs_NeverThePayload()
    {
        await AddRows(1);
        var logger = new ListLogger<OutboxPublisher>();

        await CreatePublisher(new FakeProducer { Fail = true }, logger).PublishBatchAsync(CancellationToken.None);
        await CreatePublisher(new FakeProducer(), logger).PublishBatchAsync(CancellationToken.None);

        logger.Messages.Should().NotBeEmpty();
        logger.Messages.Should().NotContain(m => m.Contains("Secret Patient Name") || m.Contains("care.patients"));
    }

    [Fact] // CA-148
    public async Task TwoPublishers_AtTheSameTime_PublishEveryRowExactlyOnce()
    {
        await AddRows(60);
        var producer = new CountingProducer();
        var first = CreatePublisher(producer);
        var second = CreatePublisher(producer);

        // Each publisher polls until no unsent row is left. A row locked by the other one is skipped, not waited for.
        async Task Drain(OutboxPublisher publisher)
        {
            for (var round = 0; round < 50 && (await Rows()).Values.Any(r => r.SentAt is null); round++)
                await publisher.PublishBatchAsync(CancellationToken.None);
        }
        await Task.WhenAll(Drain(first), Drain(second));

        producer.Keys.Should().HaveCount(60).And.OnlyHaveUniqueItems();
        (await Rows()).Values.Should().OnlyContain(r => r.SentAt != null && r.Attempts == 1);
    }

    [Fact] // CA-149
    public async Task WhileOnePublisherHoldsTheRows_TheOtherSkipsThem_AndNothingIsSentTwice()
    {
        await AddRows(3);
        var gate = new TaskCompletionSource();
        var firstProducer = new CountingProducer { WaitFor = gate.Task };
        var secondProducer = new CountingProducer();

        var firstRun = CreatePublisher(firstProducer).PublishBatchAsync(CancellationToken.None);
        await firstProducer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the first publisher is inside Kafka and holds all 3 rows

        var secondResult = await CreatePublisher(secondProducer).PublishBatchAsync(CancellationToken.None);

        secondResult.Should().BeFalse();
        secondProducer.Keys.Should().BeEmpty();

        gate.SetResult();
        await firstRun;
        firstProducer.Keys.Should().HaveCount(3);
        (await Rows()).Values.Should().OnlyContain(r => r.SentAt != null && r.Attempts == 1);
    }

    private sealed class CountingProducer : IEventProducer
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _keys = new();
        public IReadOnlyCollection<string> Keys => _keys;
        public Task? WaitFor { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ProduceAsync(string topic, string key, string type, string payload, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            if (WaitFor is not null) await WaitFor;
            _keys.Enqueue(key);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeProducer : IEventProducer
    {
        public bool Fail { get; set; }
        public int Calls { get; private set; }
        public List<(string Topic, string Key, string Type, string Payload)> Sent { get; } = [];

        public Task ProduceAsync(string topic, string key, string type, string payload, CancellationToken cancellationToken)
        {
            Calls++;
            if (Fail) throw new InvalidOperationException("Kafka is down (fake).");
            Sent.Add((topic, key, type, payload));
            return Task.CompletedTask;
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + exception?.Message);
    }
}
