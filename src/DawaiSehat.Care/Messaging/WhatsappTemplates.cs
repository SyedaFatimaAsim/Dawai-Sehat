using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Messaging;

/// <summary>
/// The two approved caregiver templates. Names and parameter order are COPIED from the Reminder service's
/// WhatsappTemplates on purpose (they must equal WhatsApp Manager exactly). One method per template, so a caller
/// cannot mix up {{1}} and {{2}}.
/// </summary>
public class WhatsappTemplates(IOptions<WhatsappOptions> options)
{
    public const string MissedDoseName = "caregiver_missed_dose";
    public const string UnwellAlertName = "caregiver_unwell_alert";
    internal const int MaxParameterLength = 1024;

    /// <summary>{{1}} caregiver, {{2}} patient, {{3}} medicine + strength, {{4}} time in the patient's time zone.</summary>
    public TemplateMessage MissedDose(string caregiverName, string patientName, string medicineAndStrength, string time) =>
        Build(MissedDoseName, caregiverName, patientName, medicineAndStrength, time);

    /// <summary>{{1}} caregiver, {{2}} patient.</summary>
    public TemplateMessage UnwellAlert(string caregiverName, string patientName) =>
        Build(UnwellAlertName, caregiverName, patientName);

    private TemplateMessage Build(string name, params string[] parameters) =>
        new(name, options.Value.TemplateLanguage, parameters.Select(Sanitise).ToList());

    /// <summary>
    /// Meta rejects a parameter with a newline, a tab, 4 or more spaces in a row, or an empty value, so whitespace is
    /// collapsed. An empty or longer than 1024 characters value is a bug in the caller: it throws.
    /// </summary>
    internal static string Sanitise(string value)
    {
        var cleaned = Regex.Replace(value ?? "", @"\s+", " ").Trim();
        if (cleaned.Length == 0)
            throw new ArgumentException("A WhatsApp template parameter must not be empty.");
        if (cleaned.Length > MaxParameterLength)
            throw new ArgumentException($"A WhatsApp template parameter must not be longer than {MaxParameterLength} characters.");
        return cleaned;
    }
}
