namespace DawaiSehat.Care.Domain;

/// <summary>
/// When to take a medicine relative to food. A fixed set, never free text: a reminder must not
/// carry advice that a caregiver typed. One place, like <see cref="PatientLanguage"/>.
/// </summary>
public static class FoodInstruction
{
    public const string BeforeFood = "before_food";
    public const string AfterFood = "after_food";
    public const string AnyTime = "any_time";

    public static bool IsValid(string? value) => value is BeforeFood or AfterFood or AnyTime;
}
