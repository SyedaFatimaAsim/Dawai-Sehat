namespace DawaiSehat.Care.Domain;

/// <summary>
/// One medicine a patient takes. It belongs to a patient (PatientId); ownership is always checked
/// through the patient, never by the medicine id alone.
/// </summary>
public class Medication
{
    public Guid Id { get; set; }

    public Guid PatientId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>Optional, for example "500mg".</summary>
    public string? Strength { get; set; }

    /// <summary>How many tablets (or units) per dose, for example 1 or 0.5.</summary>
    public decimal DoseQuantity { get; set; }

    /// <summary>One of <see cref="FoodInstruction"/>.</summary>
    public string Instructions { get; set; } = FoodInstruction.AnyTime;

    /// <summary>First day, a calendar date in the patient's time zone.</summary>
    public DateOnly StartDate { get; set; }

    /// <summary>Last day (inclusive), or null when there is no end.</summary>
    public DateOnly? EndDate { get; set; }

    /// <summary>UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    public List<MedicationSchedule> Schedules { get; set; } = [];

    public const decimal MaxDoseQuantity = 20;
}
