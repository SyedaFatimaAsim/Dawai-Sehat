using DawaiSehat.Reminder.Features.HandleReplies;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Features.ReceiveReplies;

/// <summary>
/// Background job: when the reply handler threw on a stored patient message, the webhook still answered 200 and the message
/// stayed with handled_at empty. Every ReplyRetry:IntervalSeconds (30) this job takes such messages one at a time and runs the SAME
/// reply handler again. Success sets handled_at.
///
/// Limits (all in <see cref="ReplyRetryOptions"/>): at most MaxAttempts tries per message (5, the webhook's first try counts), only
/// messages younger than MaxAgeMinutes (60) and older than MinAgeSeconds (120, so it does not race the webhook that is still working on
/// a fresh message), and a message is tried again only MinAgeSeconds after its last try. At most <see cref="MaxMessagesPerRun"/> per run.
/// Rows that existed before the migration are marked handled and are never replayed.
///
/// Safe with several instances: each message is claimed by one guarded UPDATE ... FOR UPDATE SKIP LOCKED.
///
/// DELIVERY IS AT-LEAST-ONCE, NOT EXACTLY-ONCE. If the handler already sent the WhatsApp answer and something failed before
/// handled_at was written, the retry can send the fixed answer a second time. A Taken reply is protected (its UPDATE only changes a
/// Pending dose); STOP, START and the unwell safety message can be repeated. A repeated safety message is accepted: a missing one is worse.
///
/// What the retry really covers: ReplyHandler ignores a dose reply (Taken, Later, NotTaken) older than 10 minutes (MaxReplyAge), so such a
/// reply retried later is marked handled with no change and no answer. Only an unwell reply is really retried for up to MaxAgeMinutes.
/// A retried unwell reply can write a second PatientUnwell outbox row (new event id; Care does not dedupe), so a caregiver may get two alerts.
/// A failed STOP retried after the patient's newer START can opt the patient out after the newer message (accepted). A reply from a number
/// Reminder does not know yet is marked handled and never retried. Deploy: stop old Reminder instances before the migration (see the hand-off notes).
/// Logs: row id, attempt number and error type only. Never a number, a name, the text or the WhatsApp message id.
/// </summary>
public sealed class ReplyRetryService(
    IServiceScopeFactory scopeFactory, TimeProvider clock, IOptions<ReplyRetryOptions> options, ILogger<ReplyRetryService> logger)
    : BackgroundService
{
    public const int MaxMessagesPerRun = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.IntervalSeconds), clock);

        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // the app is stopping
            }
            catch (Exception e)
            {
                // For example the database is down. Log the type only and try again at the next interval.
                logger.LogWarning("Reply retry run failed ({Reason}); will retry at the next interval.", e.GetType().Name);
            }
        }
        while (await WaitForNextTickAsync(timer, stoppingToken));
    }

    /// <summary>One run. Returns how many messages were handled successfully.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var handled = 0;
        for (var i = 0; i < MaxMessagesPerRun; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A new scope per message: its own database context, so one failure cannot leave a broken context for the next message.
            using var scope = scopeFactory.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IInboundMessageStore>();

            var claimed = await store.ClaimForRetryAsync(options.Value, cancellationToken);
            if (claimed is null) break; // nothing (more) is due

            if (await TryHandleAsync(scope.ServiceProvider, store, claimed, cancellationToken)) handled++;
        }

        if (handled > 0) logger.LogInformation("Reply retry: {Count} message(s) handled.", handled);
        return handled;
    }

    private async Task<bool> TryHandleAsync(
        IServiceProvider services, IInboundMessageStore store, ClaimedInboundMessage claimed, CancellationToken cancellationToken)
    {
        try
        {
            await services.GetRequiredService<IReplyHandler>().HandleAsync(claimed.Message, cancellationToken);
            await store.MarkHandledAsync(claimed.Message.WhatsappMessageId, cancellationToken);
            logger.LogInformation("Reply retry: message {RowId} handled on attempt {Attempt}.", claimed.RowId, claimed.Attempt);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The attempt was already counted when the message was claimed. The loop goes on with the next message.
            logger.LogError("Reply retry failed for message {RowId} on attempt {Attempt}: {ErrorType}", claimed.RowId, claimed.Attempt, e.GetType().Name);
            if (claimed.Attempt >= options.Value.MaxAttempts)
                logger.LogWarning("Reply retry: message {RowId} reached {Max} attempts and stays unhandled.", claimed.RowId, options.Value.MaxAttempts);
            return false;
        }
    }

    private static async Task<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try { return await timer.WaitForNextTickAsync(stoppingToken); }
        catch (OperationCanceledException) { return false; }
    }
}

public static class ReplyRetryServiceCollectionExtensions
{
    /// <summary>
    /// Checks the ReplyRetry settings at start (always). The sweeper itself starts only when "ConnectionStrings:reminder-db" is set and
    /// "ReplyRetry:Enabled" is not false. Returns true when it was added.
    /// </summary>
    public static bool AddReplyRetry(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ReplyRetryOptions>().Bind(configuration.GetSection("ReplyRetry")).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ReplyRetryOptions>, ReplyRetryOptionsValidator>();

        var enabled = configuration.GetValue("ReplyRetry:Enabled", true);
        if (!enabled || string.IsNullOrWhiteSpace(configuration.GetConnectionString("reminder-db"))) return false;

        services.AddHostedService<ReplyRetryService>();
        return true;
    }
}
