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
    public string? Times { get; set; }
    public Guid? MatchedMedicineId { get; set; }
    public double? Confidence { get; set; }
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
