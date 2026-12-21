namespace DawaiSehat.Prescription.Domain;

public enum PrescriptionStatus { Draft = 0, Ready = 1, Confirmed = 2, Failed = 3 }

public enum PrescriptionItemStatus { Pending = 0, Accepted = 1, Rejected = 2, Added = 3 }

/// <summary>An uploaded prescription photo and its draft. Owned by one caregiver (the id from the JWT sub claim).</summary>
public class PrescriptionDraft
{
    public Guid Id { get; set; }
    public Guid CaregiverId { get; set; }
    public byte[] Image { get; set; } = [];
    public string ContentType { get; set; } = "";
    public int SizeBytes { get; set; }
    public PrescriptionStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    /// <summary>Error type only (for example "ReaderTimeout") when Status is Failed. Never prescription content.</summary>
    public string? FailureReason { get; set; }
    public List<PrescriptionItem> Items { get; set; } = [];
}

/// <summary>One medicine line read from the photo. The caregiver checks it before it becomes a real medicine in Care.</summary>
public class PrescriptionItem
{
    public Guid Id { get; set; }
    public Guid PrescriptionId { get; set; }
    public int Position { get; set; }
    public string ExtractedName { get; set; } = "";
    public string? Strength { get; set; }
    public string? Dose { get; set; }
    /// <summary>Times per day as digits, for example "2".</summary>
    public string? Times { get; set; }
    public string? Duration { get; set; }
    /// <summary>"before food" or "after food".</summary>
    public string? FoodInstruction { get; set; }
    public Guid? MatchedMedicineId { get; set; }
    public double? Confidence { get; set; }
    /// <summary>True when the strength read from the photo differs from the matched catalog strength.</summary>
    public bool StrengthMismatch { get; set; }
    /// <summary>True when no strength was read and the medicine exists in more than one.</summary>
    public bool StrengthUnverified { get; set; }
    /// <summary>True when the written form word (Tab, Syp, ...) differs from the matched catalog form.</summary>
    public bool FormMismatch { get; set; }
    public PrescriptionItemStatus Status { get; set; }
}

/// <summary>One call to the AI model. Numbers and error type only: NEVER prescription content.</summary>
public class ExtractionRun
{
    public Guid Id { get; set; }
    public Guid PrescriptionId { get; set; }
    public string Model { get; set; } = "";
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int DurationMs { get; set; }
    public string? ErrorType { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// How many uploads a caregiver started on one UTC day. It only ever goes up: deleting a prescription does not lower it,
/// so "delete and upload again" cannot get around the daily limit. No prescription content, only an id, a date and a number.
/// </summary>
public class UploadCounter
{
    public Guid CaregiverId { get; set; }
    public DateOnly Day { get; set; }
    public int Count { get; set; }
}
