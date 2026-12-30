using DawaiSehat.Reminder.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DawaiSehat.Reminder.Features.ReceiveReplies;

public sealed class PostgresInboundMessageStore(ReminderDbContext db, TimeProvider clock) : IInboundMessageStore
{
    public async Task<bool> TryAddAsync(InboundMessage message, CancellationToken cancellationToken)
    {
        // An unknown type must fail loudly, not be saved as "text".
        var type = message.Type switch
        {
            InboundMessageType.Text => "text",
            InboundMessageType.Audio => "audio",
            _ => throw new ArgumentOutOfRangeException(nameof(message), message.Type, "Unknown message type"),
        };

        // One statement, decided by the database: "insert this row unless the id already exists".
        // Checking first ("does it exist?") and inserting second would race when Meta delivers the same
        // message twice at the same moment. ON CONFLICT cannot race: the unique index settles it.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inbound_messages
                (id, whatsapp_message_id, from_number, type, body, media_id, sent_at, received_at)
            VALUES
                ({Guid.CreateVersion7()}, {message.WhatsappMessageId}, {message.From}, {type},
                 {message.Body}, {message.MediaId}, {message.SentAt?.ToUniversalTime()}, {message.ReceivedAt.ToUniversalTime()})
            ON CONFLICT (whatsapp_message_id) DO NOTHING
            """, cancellationToken);

        return inserted == 1; // 0 = duplicate, nothing saved
    }

    public async Task MarkHandledAsync(string whatsappMessageId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        // Guarded: only a message that is not handled yet changes, so the first handled_at is kept.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE inbound_messages SET handled_at = {now}
            WHERE whatsapp_message_id = {whatsappMessageId} AND handled_at IS NULL
            """, cancellationToken);
    }

    public async Task<RecordedFailure?> RecordFailureAsync(string whatsappMessageId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        // RETURNING gives back the row id and the new attempt count (plain Npgsql command, like the claim below).
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand("""
            UPDATE inbound_messages SET handle_attempts = handle_attempts + 1, last_attempt_at = @now
            WHERE whatsapp_message_id = @id AND handled_at IS NULL
            RETURNING id, handle_attempts
            """, connection);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("id", whatsappMessageId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new RecordedFailure(reader.GetGuid(0), reader.GetInt32(1)) : null;
    }

    public async Task<ClaimedInboundMessage?> ClaimForRetryAsync(ReplyRetryOptions options, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().ToUniversalTime();
        var minAge = TimeSpan.FromSeconds(options.MinAgeSeconds);

        // ONE statement does the choosing and the claiming. The inner SELECT picks the oldest message that is due; FOR UPDATE SKIP LOCKED
        // means a second instance running at the same moment skips a row the first one holds and takes the next. The UPDATE counts the
        // attempt and sets last_attempt_at, so even after the lock is gone the row is no longer "due" for the other instance.
        // RETURNING gives the row back (UPDATE ... RETURNING does not fit EF's query API, so this uses the plain Npgsql command).
        const string sql = """
            UPDATE inbound_messages SET handle_attempts = handle_attempts + 1, last_attempt_at = @now
            WHERE id = (
                SELECT id FROM inbound_messages
                WHERE handled_at IS NULL
                  AND handle_attempts < @maxAttempts
                  AND received_at > @oldest
                  AND received_at < @newest
                  AND (last_attempt_at IS NULL OR last_attempt_at < @retryBefore)
                ORDER BY received_at, id
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING id, whatsapp_message_id, from_number, type, body, media_id, sent_at, received_at, handle_attempts
            """;

        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("maxAttempts", options.MaxAttempts);
        command.Parameters.AddWithValue("oldest", now - TimeSpan.FromMinutes(options.MaxAgeMinutes));
        command.Parameters.AddWithValue("newest", now - minAge);
        command.Parameters.AddWithValue("retryBefore", now - minAge);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;

        var message = new InboundMessage(
            WhatsappMessageId: reader.GetString(1),
            From: reader.GetString(2),
            Type: reader.GetString(3) == "audio" ? InboundMessageType.Audio : InboundMessageType.Text,
            Body: reader.IsDBNull(4) ? null : reader.GetString(4),
            MediaId: reader.IsDBNull(5) ? null : reader.GetString(5),
            SentAt: reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            ReceivedAt: reader.GetFieldValue<DateTimeOffset>(7));
        return new ClaimedInboundMessage(reader.GetGuid(0), reader.GetInt32(8), message);
    }
}
