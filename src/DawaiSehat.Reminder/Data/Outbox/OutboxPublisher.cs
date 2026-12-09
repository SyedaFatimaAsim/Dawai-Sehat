using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Reminder.Data.Outbox;

/// <summary>
/// Background job: every few seconds it sends the unsent outbox rows to Kafka, oldest first.
/// Delivery is "at least once": if the app stops after Kafka confirmed but before the row is marked sent,
/// the event is sent again. The reader skips events it already saw (by EventId).
/// </summary>
public sealed class OutboxPublisher(
    IServiceScopeFactory scopeFactory, IEventProducer producer, TimeProvider clock, ILogger<OutboxPublisher> logger)
    : BackgroundService
{
    public const int BatchSize = 20;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var moreWaiting = false;
            try
            {
                moreWaiting = await PublishBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // For example the database is down. Log the type only, then try again at the next poll.
                logger.LogWarning("Outbox poll failed ({Reason}); will retry.", e.GetType().Name);
            }

            if (!moreWaiting) await DelayAsync(stoppingToken);
        }
    }

    private static async Task DelayAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(PollInterval, stoppingToken); }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    /// <summary>
    /// One poll: sends up to <see cref="BatchSize"/> unsent rows, oldest first.
    /// Returns true when the batch was full and all of it was sent (more rows may be waiting: poll again at once).
    /// Returns false when nothing is left or when sending failed (the rest stays for the next poll).
    /// </summary>
    public async Task<bool> PublishBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReminderDbContext>();

        var batch = await db.OutboxMessages
            .Where(m => m.SentAt == null)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        var sent = 0;
        foreach (var message in batch)
        {
            message.Attempts++;
            try
            {
                await producer.ProduceAsync(message.Topic, message.Key, message.Type, message.Payload, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Keep the row unsent (the attempt is counted) and STOP: sending later rows first would break the order.
                // Never log the payload: it holds patient data.
                await db.SaveChangesAsync(CancellationToken.None);
                logger.LogWarning("Outbox event {EventId} not sent (attempt {Attempts}): {Reason}",
                    message.Id, message.Attempts, e.GetType().Name);
                return false;
            }

            // Marked sent only AFTER Kafka confirmed. Saved one by one, so a crash loses at most one mark.
            message.SentAt = clock.GetUtcNow();
            await db.SaveChangesAsync(CancellationToken.None);
            sent++;
        }

        if (sent > 0) logger.LogInformation("Outbox: sent {Count} event(s).", sent);
        return batch.Count == BatchSize;
    }
}
