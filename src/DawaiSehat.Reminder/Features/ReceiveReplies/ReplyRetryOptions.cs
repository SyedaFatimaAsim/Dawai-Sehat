using Microsoft.Extensions.Options;

namespace DawaiSehat.Reminder.Features.ReceiveReplies;

/// <summary>
/// Bound to the "ReplyRetry" configuration section (environment variable ReplyRetry__IntervalSeconds, and so on).
/// The sweeper that runs the reply handler again on stored messages that were never handled (the handler threw).
/// </summary>
public class ReplyRetryOptions
{
    /// <summary>false = the sweeper does not start at all (a failed handler is then never retried).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the sweeper runs. Minimum 1.</summary>
    public int IntervalSeconds { get; set; } = 30;

    /// <summary>Handler failures plus sweeper tries per message, the webhook's first try included. After this the message stays unhandled. Minimum 1.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Messages older than this are not retried any more. Minimum 1.</summary>
    public int MaxAgeMinutes { get; set; } = 60;

    /// <summary>
    /// A message must be at least this old before the sweeper touches it (the webhook may still be handling it), and a message is
    /// tried again only this long after its last attempt. Minimum 1.
    /// </summary>
    public int MinAgeSeconds { get; set; } = 120;
}

/// <summary>Checks the ReplyRetry settings at start, so a typo stops the app instead of silently turning the retry off.</summary>
public sealed class ReplyRetryOptionsValidator : IValidateOptions<ReplyRetryOptions>
{
    public ValidateOptionsResult Validate(string? name, ReplyRetryOptions o)
    {
        var errors = new List<string>();
        if (o.IntervalSeconds < 1) errors.Add("ReplyRetry:IntervalSeconds must be at least 1.");
        if (o.MaxAttempts < 1) errors.Add("ReplyRetry:MaxAttempts must be at least 1.");
        if (o.MaxAgeMinutes < 1) errors.Add("ReplyRetry:MaxAgeMinutes must be at least 1.");
        if (o.MinAgeSeconds < 1) errors.Add("ReplyRetry:MinAgeSeconds must be at least 1.");
        // A message must be old enough for the sweeper AND young enough to be retried: otherwise nothing could ever be retried.
        if (o.MaxAgeMinutes >= 1 && o.MinAgeSeconds >= 1 && o.MaxAgeMinutes * 60L <= o.MinAgeSeconds)
            errors.Add("ReplyRetry:MaxAgeMinutes must be longer than ReplyRetry:MinAgeSeconds.");

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
