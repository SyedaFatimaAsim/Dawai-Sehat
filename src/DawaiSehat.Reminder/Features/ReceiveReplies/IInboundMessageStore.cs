namespace DawaiSehat.Reminder.Features.ReceiveReplies;

/// <summary>A stored message the retry sweeper took for another try, with the row id and the attempt number (for logs: never the content).</summary>
public sealed record ClaimedInboundMessage(Guid RowId, int Attempt, InboundMessage Message);

/// <summary>Result of <see cref="IInboundMessageStore.RecordFailureAsync"/>: row id and attempts so far.</summary>
public sealed record RecordedFailure(Guid RowId, int Attempts);

public interface IInboundMessageStore
{
    /// <summary>Saves the message. Returns false, saving nothing, if this WhatsApp message id was already stored.</summary>
    Task<bool> TryAddAsync(InboundMessage message, CancellationToken cancellationToken);

    /// <summary>The reply handler finished with this message (also when it ignored it): sets handled_at once. A second call changes nothing.</summary>
    Task MarkHandledAsync(string whatsappMessageId, CancellationToken cancellationToken);

    /// <summary>The reply handler failed on this message: counts one attempt and keeps handled_at empty, so the retry sweeper can try again.</summary>
    /// <returns>The row id and the new attempt count (for logs), or null when the message is not found or already handled.</returns>
    Task<RecordedFailure?> RecordFailureAsync(string whatsappMessageId, CancellationToken cancellationToken);

    /// <summary>
    /// For the retry sweeper: takes ONE unhandled message that is due for another try and counts the attempt, in a single guarded statement
    /// (so several instances never take the same message). Returns null when nothing is due.
    /// </summary>
    Task<ClaimedInboundMessage?> ClaimForRetryAsync(ReplyRetryOptions options, CancellationToken cancellationToken);
}
