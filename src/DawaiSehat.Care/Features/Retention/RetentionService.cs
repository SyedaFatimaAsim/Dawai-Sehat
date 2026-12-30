using DawaiSehat.Care.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Features.Retention;

/// <summary>
/// Background job: deletes old rows so the tables do not grow forever. Every Retention:IntervalMinutes (60) it goes through a
/// fixed list of tables (see <see cref="BuildRules"/>) and deletes the rows older than that table's number of days.
/// It NEVER touches patients, medications, caregivers or unsent outbox rows.
///
/// How: small DELETE statements of Retention:BatchSize rows (1000), repeated until a batch is not full, at most
/// <see cref="MaxBatchesPerRun"/> batches per table and run, so one run stays short; the next run continues.
/// Safe with several instances: a row that is already gone (or locked by the other instance) is simply skipped.
/// A failure is logged by exception TYPE only (never row data) and the job tries again at the next interval.
/// </summary>
public sealed class RetentionService(
    IServiceScopeFactory scopeFactory, TimeProvider clock, IOptions<RetentionOptions> options, ILogger<RetentionService> logger)
    : BackgroundService
{
    public const int MaxBatchesPerRun = 20;

    /// <summary>
    /// One table to clean: rows with <c>TimestampColumn</c> older than <c>Days</c> (and matching <c>ExtraCondition</c>) are deleted.
    /// ExtraCondition: constants only, never user input (it is put into the SQL text).
    /// </summary>
    internal sealed record RetentionRule(string Table, string TimestampColumn, string? ExtraCondition, int Days);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.Value.IntervalMinutes), clock);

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
                logger.LogError("Retention run failed ({Reason}); will retry at the next interval.", e.GetType().Name);
            }
        }
        while (await WaitForNextTickAsync(timer, stoppingToken));
    }

    /// <summary>One run over all tables. Returns how many rows were deleted. A failing table is logged and the others still run.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CareDbContext>();

        var total = 0;
        foreach (var rule in BuildRules(options.Value).Where(r => r.Days > 0)) // days 0 = never delete this table
        {
            try
            {
                var deleted = await PurgeAsync(db, rule, now - TimeSpan.FromDays(rule.Days), cancellationToken);
                total += deleted;
                if (deleted > 0) logger.LogInformation("Retention: deleted {Count} row(s) from {Table}.", deleted, rule.Table);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                logger.LogError("Retention failed for {Table} ({Reason}); will retry at the next interval.", rule.Table, e.GetType().Name);
            }
        }
        return total;
    }

    private async Task<int> PurgeAsync(CareDbContext db, RetentionRule rule, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        // Table and column names come from the fixed list above, never from user input. The values are real SQL parameters.
        // ctid = ANY(ARRAY(...)) lets PostgreSQL find the chosen rows directly. It is safe because FOR UPDATE locks the chosen rows, so
        // they cannot move (and get a new ctid) before the DELETE runs; needs PostgreSQL 14 or newer. FOR UPDATE SKIP LOCKED: if another instance is
        // deleting the same rows right now, we skip them instead of waiting.
        var extra = rule.ExtraCondition is null ? "" : $" AND {rule.ExtraCondition}";
        var sql = $"DELETE FROM {rule.Table} WHERE ctid = ANY(ARRAY(" +
                  $"SELECT ctid FROM {rule.Table} WHERE {rule.TimestampColumn} < {{0}}{extra} " +
                  $"ORDER BY {rule.TimestampColumn} LIMIT {{1}} FOR UPDATE SKIP LOCKED))";

        var batchSize = options.Value.BatchSize;
        var total = 0;
        for (var batch = 0; batch < MaxBatchesPerRun; batch++)
        {
            var deleted = await db.Database.ExecuteSqlRawAsync(sql, [cutoff, batchSize], cancellationToken);
            total += deleted;
            if (deleted < batchSize) return total; // the last (not full) batch: nothing more old to delete
        }

        // All batches were full: there may be more old rows. The next run continues.
        logger.LogInformation("Retention: {Table} reached the limit of {Batches} batches per run ({Count} rows deleted); the next run continues.", rule.Table, MaxBatchesPerRun, total);
        return total;
    }

    internal static RetentionRule[] BuildRules(RetentionOptions o) =>
    [
        // Only rows already sent to Kafka (sent_at is set). Unsent rows are never deleted.
        new("outbox_messages", "sent_at", "sent_at IS NOT NULL", o.OutboxSentDays),
        new("processed_events", "processed_at", null, o.ProcessedEventsDays),
        // A dose is old by the time it was due, not by the time Care last updated the row.
        new("dose_status", "scheduled_at", null, o.DoseStatusDays),
        new("caregiver_alerts", "created_at", null, o.AlertsDays),
    ];

    private static async Task<bool> WaitForNextTickAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try { return await timer.WaitForNextTickAsync(stoppingToken); }
        catch (OperationCanceledException) { return false; }
    }
}
