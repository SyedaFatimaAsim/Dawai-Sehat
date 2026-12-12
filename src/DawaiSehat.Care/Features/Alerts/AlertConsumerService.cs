using DawaiSehat.Contracts;
using Npgsql;

namespace DawaiSehat.Care.Features.Alerts;

/// <summary>
/// Background job: reads the "doses" topic (DoseMissed, DoseTaken, PatientUnwell) and handles each message with
/// <see cref="AlertEventHandler"/>. The Kafka offset is committed only AFTER the alert row is saved. If the app stops
/// in between, Kafka delivers the message again and the handler skips it (it remembers the event id).
/// A failed WhatsApp send does NOT block the topic: the alert row stays, the offset is committed, and AlertRetryService
/// sends the message again later.
/// Same structure as the Reminder service's ScheduleSyncService, copied on purpose.
/// </summary>
public sealed class AlertConsumerService(
    IServiceScopeFactory scopeFactory, IEventConsumer consumer, ILogger<AlertConsumerService> logger)
    : BackgroundService
{
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Consume blocks the thread; yield first so the host can finish starting the other services.
        await Task.Yield();
        consumer.Subscribe([Topics.Doses]);
        logger.LogInformation("Alert consumer started (topic {Topic}, group {Group}).", Topics.Doses, KafkaEventConsumer.GroupId);

        while (!stoppingToken.IsCancellationRequested)
        {
            ConsumedMessage? message;
            try
            {
                message = consumer.Consume(PollTimeout, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // For example the broker is unreachable. Log the type only, then try again.
                logger.LogWarning("Kafka read failed ({Reason}); will retry.", e.GetType().Name);
                await DelayAsync(stoppingToken);
                continue;
            }

            if (message is null) continue;

            // Same message again and again until it is saved: skipping it would lose an alert.
            var failures = 0;
            while (!stoppingToken.IsCancellationRequested && !await ProcessOnceAsync(message, stoppingToken))
            {
                failures++;
                LogRepeatedFailure(message, failures);
                await DelayAsync(stoppingToken);
            }
        }
    }

    /// <summary>
    /// One attempt for one message. Returns true when the message is finished (alert saved, duplicate, unknown patient,
    /// unreadable, or refused by the database as bad data) and its offset was committed. Returns false when the
    /// database failed: nothing is committed, the caller tries the same message again.
    /// </summary>
    public async Task<bool> ProcessOnceAsync(ConsumedMessage message, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<AlertEventHandler>();
            var result = await handler.HandleAsync(message.EventType, message.Payload, cancellationToken);

            if (result == HandleResult.Unreadable)
            {
                // Poison message: say where it is, never what it says. Skipped so it cannot block the topic.
                logger.LogWarning("Unreadable message skipped (topic {Topic}, partition {Partition}, offset {Offset}).",
                    message.Topic, message.Partition, message.Offset);
            }
        }
        catch (Exception e) when (IsPermanentDataError(e))
        {
            // The database refused the DATA itself (bad value, constraint). Retrying can never help, and it would
            // freeze the partition. The transaction was rolled back; skip and commit. Position only, never the data.
            logger.LogWarning("Message rejected by the database and skipped (topic {Topic}, partition {Partition}, offset {Offset}, sqlstate {SqlState}).",
                message.Topic, message.Partition, message.Offset, FindPostgresException(e)!.SqlState);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // For example the database is down. Log the type only; no commit, so the message is not lost.
            logger.LogWarning("Could not save message (topic {Topic}, partition {Partition}, offset {Offset}): {Reason}. Will retry.",
                message.Topic, message.Partition, message.Offset, e.GetType().Name);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false; // shutting down: no commit, the message comes again on the next start
        }

        Commit(message);
        return true;
    }

    /// <summary>
    /// A message that keeps failing blocks the topic (alerts behind it wait), so someone must notice: after every 10th
    /// failed try (about every 20 seconds) it is logged as an ERROR. Position only, never the data.
    /// </summary>
    public void LogRepeatedFailure(ConsumedMessage message, int failures)
    {
        if (failures % 10 != 0) return;
        logger.LogError("Message still failing after {Failures} tries; the topic is blocked behind it (topic {Topic}, partition {Partition}, offset {Offset}).",
            failures, message.Topic, message.Partition, message.Offset);
    }

    /// <summary>
    /// SQLSTATE class 22 = data exception (value too long, bad character), class 23 = integrity constraint violation.
    /// Connection and timeout errors have other states (or are not PostgresException), so they still retry.
    /// Note on 23503 (foreign key): it is class 23 too, so it is skipped, not retried. It happens when the patient or the
    /// caregiver was deleted between the lookup and the insert. The alert is then lost on purpose: retrying could never
    /// succeed because the row it points to is gone.
    /// </summary>
    private static bool IsPermanentDataError(Exception e) =>
        FindPostgresException(e)?.SqlState is { } state && (state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("23", StringComparison.Ordinal));

    // EF Core often wraps the PostgreSQL error (for example in DbUpdateException).
    private static PostgresException? FindPostgresException(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is PostgresException pg) return pg;
        return null;
    }

    private void Commit(ConsumedMessage message)
    {
        try
        {
            consumer.Commit(message);
        }
        catch (Exception e)
        {
            // The alert is saved already. A failed commit only means Kafka may deliver the message again (a duplicate, skipped).
            logger.LogWarning("Offset commit failed (topic {Topic}, partition {Partition}, offset {Offset}): {Reason}.",
                message.Topic, message.Partition, message.Offset, e.GetType().Name);
        }
    }

    private static async Task DelayAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(RetryDelay, stoppingToken); }
        catch (OperationCanceledException) { /* shutting down */ }
    }
}
