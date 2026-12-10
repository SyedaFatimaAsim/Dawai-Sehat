namespace DawaiSehat.Care.Features.Alerts;

/// <summary>Bound to the "Alerts" configuration section (environment variable Alerts__RetrySeconds).</summary>
public class AlertOptions
{
    /// <summary>How often the retry job looks for alerts whose WhatsApp message was not sent. Minimum 1.</summary>
    public int RetrySeconds { get; set; } = 30;
}
