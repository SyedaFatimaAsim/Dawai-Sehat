namespace DawaiSehat.Care.Domain;

/// <summary>The languages a reminder can be sent in. One place, so the rule is not repeated.</summary>
public static class PatientLanguage
{
    public const string Urdu = "ur";
    public const string English = "en";

    public static bool IsValid(string? value) => value is Urdu or English;
}
