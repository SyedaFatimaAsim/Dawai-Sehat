using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Features.Retention;

/// <summary>Checks the Retention settings at start, so a typo stops the app instead of deleting the wrong thing.</summary>
public sealed class RetentionOptionsValidator : IValidateOptions<RetentionOptions>
{
    private const int MinInboundMessagesDays = 8;

    public ValidateOptionsResult Validate(string? name, RetentionOptions o)
    {
        var errors = new List<string>();

        if (o.IntervalMinutes < 1) errors.Add("Retention:IntervalMinutes must be at least 1.");
        if (o.BatchSize < 1) errors.Add("Retention:BatchSize must be at least 1.");

        CheckDays(errors, "OutboxSentDays", o.OutboxSentDays);
        CheckDays(errors, "ProcessedEventsDays", o.ProcessedEventsDays);
        CheckDays(errors, "InboundMessagesDays", o.InboundMessagesDays);

        // The unique whatsapp_message_id in inbound_messages is the wall against Meta delivering the same webhook again. Meta retries for
        // a short time only, but a row deleted too early would let a late retry be handled twice. So: 0 (never) or at least 8 days.
        if (o.InboundMessagesDays is > 0 and < MinInboundMessagesDays)
            errors.Add($"Retention:InboundMessagesDays must be 0 (never delete) or at least {MinInboundMessagesDays}.");

        // If processed_events forgets an event id while Kafka can still deliver that event again, the event would be applied twice.
        // (Second walls exist: Reminder ignores an older schedule snapshot through schedule_versions; Care has a unique source_event_id on alerts.
        // They are a safety net, not a reason to shorten this.)
        if (o.KafkaRetentionDays < 1) errors.Add("Retention:KafkaRetentionDays must be at least 1.");
        else if (o.ProcessedEventsDays > 0 && o.ProcessedEventsDays <= o.KafkaRetentionDays)
            errors.Add($"Retention:ProcessedEventsDays must be 0 (never delete) or longer than Retention:KafkaRetentionDays ({o.KafkaRetentionDays} days, so at least {o.KafkaRetentionDays + 1}).");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void CheckDays(List<string> errors, string setting, int days)
    {
        if (days < 0) errors.Add($"Retention:{setting} must be 0 (never delete) or more.");
    }
}
