namespace DawaiSehat.Reminder.Features.ReceiveReplies;

/// <summary>A stored message the retry sweeper took for another try, with the row id and the attempt number (for logs: never the content).</summary>
public sealed record ClaimedInboundMessage(Guid RowId, int Attempt, InboundMessage Message);

public interface IInboundMessageStore
{
    /// <summary>Saves the message. Returns false, saving nothing, if this WhatsApp message id was already stored.</summary>
    Task<bool> TryAddAsync(InboundMessage message, CancellationToken cancellationToken);

    /// <summary>The reply handler finished with this message (also when it ignored it): sets handled_at once. A second call changes nothing.</summary>
    Task MarkHandledAsync(string whatsappMessageId, CancellationToken cancellationToken);

    /// <summary>The reply handler failed on this message: counts one attempt and keeps handled_at empty, so the retry sweeper can try again.</summary>
    Task RecordFailureAsync(string whatsappMessageId, CancellationToken cancellationToken);

    /// <summary>
    /// For the retry sweeper: takes ONE unhandled message that is due for another try and counts the attempt, in a single guarded statement
    /// (so several instances never take the same message). Returns null when nothing is due.
    /// </summary>
    Task<ClaimedInboundMessage?> ClaimForRetryAsync(ReplyRetryOptions options, CancellationToken cancellationToken);
}
