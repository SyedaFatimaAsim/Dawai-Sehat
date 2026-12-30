using System.Collections.Concurrent;
using DawaiSehat.Reminder.Features.ReceiveReplies;

namespace DawaiSehat.Reminder.Tests.Webhook;

/// <summary>Test fake for the inbound message store: no database, easy to inspect.</summary>
public sealed class InMemoryInboundMessageStore : IInboundMessageStore
{
    private readonly ConcurrentDictionary<string, InboundMessage> _messages = new();

    public IReadOnlyCollection<InboundMessage> All => _messages.Values.ToArray();

    public Task<bool> TryAddAsync(InboundMessage message, CancellationToken cancellationToken) =>
        Task.FromResult(_messages.TryAdd(message.WhatsappMessageId, message));

    public ConcurrentQueue<string> Handled { get; } = new();
    public ConcurrentQueue<string> Failed { get; } = new();

    public Task MarkHandledAsync(string whatsappMessageId, CancellationToken cancellationToken)
    {
        Handled.Enqueue(whatsappMessageId);
        return Task.CompletedTask;
    }

    public Task RecordFailureAsync(string whatsappMessageId, CancellationToken cancellationToken)
    {
        Failed.Enqueue(whatsappMessageId);
        return Task.CompletedTask;
    }

    // The retry sweeper is tested against the real database (ReplyRetryTests).
    public Task<ClaimedInboundMessage?> ClaimForRetryAsync(ReplyRetryOptions options, CancellationToken cancellationToken) =>
        Task.FromResult<ClaimedInboundMessage?>(null);
}
