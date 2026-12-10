namespace DawaiSehat.Care.Data;

/// <summary>An event id Care has already handled. A second delivery of the same event finds its id here and is skipped.</summary>
public class ProcessedEvent
{
    public Guid EventId { get; set; }

    /// <summary>UTC.</summary>
    public DateTimeOffset ProcessedAt { get; set; }
}
