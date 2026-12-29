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
    /// One poll: claims up to <see cref="BatchSize"/> unsent rows, oldest first, and sends them.
    /// Returns true when the batch was full and all of it was sent (more rows may be waiting: poll again at once).
    /// Returns false when nothing is left or when sending failed (the rest stays for the next poll).
    ///
    /// Several instances: the rows are claimed with SELECT ... FOR UPDATE SKIP LOCKED inside one short transaction. A second
    /// instance does not wait and does not take the same rows: it skips rows that are locked and takes the next ones.
    /// The locks end with the commit and are "short" only because the producer gives up after 15 s (MessageTimeoutMs). Trade-off
    /// (at-least-once): if the app crashes after Kafka accepted a message but before
    /// the commit, the transaction is rolled back and up to 20 events (the whole batch) are published AGAIN, and the attempt counts of
    /// that batch roll back too. The reader skips events it already saw (EventId).
    /// With SKIP LOCKED two instances may also publish events of one patient in the other order; the readers handle this
    /// (Reminder ignores an older snapshot, Care's dose status lets Taken beat Missed).
    /// </summary>
    public async Task<bool> PublishBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReminderDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var batch = await db.OutboxMessages
            .FromSql($"SELECT * FROM outbox_messages WHERE sent_at IS NULL ORDER BY created_at, id LIMIT {BatchSize} FOR UPDATE SKIP LOCKED")
            .ToListAsync(cancellationToken);

        var sent = 0;
        foreach (var message in batch)
        {
            message.Attempts++;
            try
            {
                await producer.ProduceAsync(message.Topic, message.Key, message.Type, message.Payload, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Shutting down: this row was not tried, so its attempt is not counted. Keep the marks of rows already sent.
                message.Attempts--;
                await CommitAsync(db, transaction);
                throw;
            }
            catch (Exception e)
            {
                // Keep the row unsent (the attempt is counted) and STOP the batch: the rest waits for the next poll. (With several instances the
                // order across instances is not guaranteed anyway; the readers cope, see the summary above.)
                // Never log the payload: it holds patient data.
                await CommitAsync(db, transaction);
                logger.LogWarning("Outbox event {EventId} not sent (attempt {Attempts}): {Reason}",
                    message.Id, message.Attempts, e.GetType().Name);
                return false;
            }

            // Marked sent only AFTER Kafka confirmed.
            message.SentAt = clock.GetUtcNow();
            sent++;
        }

        await CommitAsync(db, transaction);
        if (sent > 0) logger.LogInformation("Outbox: sent {Count} event(s).", sent);
        return batch.Count == BatchSize;
    }

    private static async Task CommitAsync(ReminderDbContext db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }
}
