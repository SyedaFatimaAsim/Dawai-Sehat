using System.Globalization;
using DawaiSehat.Care.Domain;
using DawaiSehat.Care.Features.Patients;

namespace DawaiSehat.Care.Features.Medications;

public static class MedicationLimits
{
    public const int MaxNameLength = 100;
    public const int MaxStrengthLength = 50;
    public const int MaxTimes = 10;
    public const int MaxMedicationsPerPatient = 30;
}

// There is deliberately no PatientId here: it comes from the URL and is checked against the token's caregiver.
// Extra JSON fields a client sends are simply ignored.
public record CreateMedicationRequest(
    string? Name,
    string? Strength,
    decimal? DoseQuantity,
    string? Instructions,
    DateOnly? StartDate,
    DateOnly? EndDate,
    string[]? Times,
    int[]? DaysOfWeek)
{
    /// <summary>The start date to save: what the client sent, or today (patient's local date) when it sent nothing.</summary>
    public DateOnly EffectiveStartDate(DateOnly today) => StartDate ?? today;

    /// <summary>The strength to save: trimmed, or null when nothing was sent or only white space and zero-width characters.</summary>
    public string? EffectiveStrength =>
        Strength is null || TextRules.IsInvisibleOnly(Strength) ? null : Strength.Trim();

    /// <summary>The days to save: what the client sent, or every day.</summary>
    public short[] EffectiveDays() =>
        DaysOfWeek is null ? MedicationSchedule.EveryDay() : DaysOfWeek.Select(d => (short)d).ToArray();

    /// <param name="today">Today's date in the patient's time zone (the default start date).</param>
    public Dictionary<string, string[]> Validate(DateOnly today)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(Name) || TextRules.IsInvisibleOnly(Name)) errors["name"] = ["Name is required."];
        else if (TextRules.HasControlCharacter(Name)) errors["name"] = ["Name must not contain line breaks, tabs or other control characters."];
        else if (Name.Trim().Length > MedicationLimits.MaxNameLength) errors["name"] = [$"Name must be at most {MedicationLimits.MaxNameLength} characters."];

        // Same rule as the name, except that an empty-looking strength is not an error: it is stored as null.
        if (EffectiveStrength is not null && TextRules.HasControlCharacter(EffectiveStrength))
            errors["strength"] = ["Strength must not contain line breaks, tabs or other control characters."];
        else if (EffectiveStrength is not null && EffectiveStrength.Length > MedicationLimits.MaxStrengthLength)
            errors["strength"] = [$"Strength must be at most {MedicationLimits.MaxStrengthLength} characters."];

        // numeric(5,2) keeps two decimals; refuse more instead of rounding a dose silently.
        if (DoseQuantity is not { } dose || dose <= 0 || dose > Medication.MaxDoseQuantity || decimal.Round(dose, 2) != dose)
            errors["doseQuantity"] = [$"Dose quantity must be more than 0 and at most {Medication.MaxDoseQuantity}, with at most 2 decimals."];

        if (!FoodInstruction.IsValid(Instructions))
            errors["instructions"] = [$"Instructions must be \"{FoodInstruction.BeforeFood}\", \"{FoodInstruction.AfterFood}\" or \"{FoodInstruction.AnyTime}\"."];

        if (EndDate is { } end && end < EffectiveStartDate(today))
            errors["endDate"] = ["End date must not be before the start date."];

        ValidateTimes(errors);
        ValidateDays(errors);
        return errors;
    }

    /// <summary>The times as TimeOnly, in the order sent. Only call after Validate found no errors.</summary>
    public IEnumerable<TimeOnly> ParsedTimes() => Times!.Select(t => TryParseTime(t)!.Value);

    private void ValidateTimes(Dictionary<string, string[]> errors)
    {
        // Length first, so a huge array is refused before the scans below.
        if (Times is null || Times.Length < 1 || Times.Length > MedicationLimits.MaxTimes)
            errors["times"] = [$"Give 1 to {MedicationLimits.MaxTimes} times."];
        else if (Times.Any(t => TryParseTime(t) is null))
            errors["times"] = ["Each time must look like HH:mm, for example 08:00 or 20:30."];
        else if (Times.Distinct().Count() != Times.Length)
            errors["times"] = ["Times must not repeat."];
    }

    private void ValidateDays(Dictionary<string, string[]> errors)
    {
        if (DaysOfWeek is null) return;
        // Length first: a huge array is refused before any scan of it (the || stops at the first true).
        if (DaysOfWeek.Length is < 1 or > 7 || DaysOfWeek.Any(d => d is < 1 or > 7) || DaysOfWeek.Distinct().Count() != DaysOfWeek.Length)
            errors["daysOfWeek"] = ["Days must be unique numbers from 1 (Monday) to 7 (Sunday)."];
    }

    // Strict by hand: exactly "HH:mm" with ASCII digits. Parsers are friendlier ("8:00", "08:00:30"), which hides typos.
    private static TimeOnly? TryParseTime(string? text)
    {
        if (text is null || text.Length != 5 || text[2] != ':') return null;
        if (!IsAsciiDigit(text[0]) || !IsAsciiDigit(text[1]) || !IsAsciiDigit(text[3]) || !IsAsciiDigit(text[4])) return null;
        var hour = (text[0] - '0') * 10 + (text[1] - '0');
        var minute = (text[3] - '0') * 10 + (text[4] - '0');
        return hour <= 23 && minute <= 59 ? new TimeOnly(hour, minute) : null;
    }

    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
}

public record MedicationResponse(
    Guid Id,
    string Name,
    string? Strength,
    decimal DoseQuantity,
    string Instructions,
    DateOnly StartDate,
    DateOnly? EndDate,
    DateTimeOffset CreatedAt,
    List<ScheduleResponse> Schedules)
{
    public static MedicationResponse From(Medication m) =>
        new(m.Id, m.Name, m.Strength, m.DoseQuantity, m.Instructions, m.StartDate, m.EndDate, m.CreatedAt,
            m.Schedules.OrderBy(s => s.TimeOfDay).Select(s => new ScheduleResponse(s.TimeOfDay.ToString("HH:mm", CultureInfo.InvariantCulture), s.DaysOfWeek)).ToList());
}

public record ScheduleResponse(string Time, short[] DaysOfWeek);
