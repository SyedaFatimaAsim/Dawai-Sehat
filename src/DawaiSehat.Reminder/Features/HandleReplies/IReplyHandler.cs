using DawaiSehat.Reminder.Features.ReceiveReplies;

namespace DawaiSehat.Reminder.Features.HandleReplies;

public interface IReplyHandler
{
    /// <summary>Acts on one newly stored patient message (dose status, STOP, answer). Messages that are not text are ignored.</summary>
    Task HandleAsync(InboundMessage message, CancellationToken cancellationToken);
}
