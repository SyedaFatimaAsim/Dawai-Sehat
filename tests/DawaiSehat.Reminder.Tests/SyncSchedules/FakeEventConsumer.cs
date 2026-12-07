using DawaiSehat.Reminder.Features.SyncSchedules;

namespace DawaiSehat.Reminder.Tests.SyncSchedules;

/// <summary>A consumer without Kafka: hands out the queued messages, remembers what was committed.</summary>
public sealed class FakeEventConsumer : IEventConsumer
{
    private readonly Queue<ConsumedMessage> _queue = new();

    public List<string> SubscribedTopics { get; } = [];

    public List<ConsumedMessage> Committed { get; } = [];

    public Action<ConsumedMessage>? OnCommit { get; set; }

    public void Enqueue(ConsumedMessage message) => _queue.Enqueue(message);

    public void Subscribe(IEnumerable<string> topics) => SubscribedTopics.AddRange(topics);

    public ConsumedMessage? Consume(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_queue.TryDequeue(out var message)) return message;

        Thread.Sleep(10); // nothing waiting: behave like a poll that timed out
        return null;
    }

    public void Commit(ConsumedMessage message)
    {
        Committed.Add(message);
        OnCommit?.Invoke(message);
    }
}
