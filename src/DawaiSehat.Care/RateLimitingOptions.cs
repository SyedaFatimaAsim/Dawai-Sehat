namespace DawaiSehat.Care;

/// <summary>
/// Rate-limit numbers (section RateLimiting). Every value is "requests per fixed window"; 0 switches that limit off.
/// The defaults here are the strict production values, so a missing section never means "no limit".
/// </summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public LoginLimit Login { get; set; } = new();
    public SignupLimit Signup { get; set; } = new();
    public WritesLimit Writes { get; set; } = new();
    public ReadsLimit Reads { get; set; } = new();

    public sealed class LoginLimit { public int PerMinute { get; set; } = 5; }
    public sealed class SignupLimit { public int PerHour { get; set; } = 3; }
    public sealed class WritesLimit { public int PerMinute { get; set; } = 60; }
    public sealed class ReadsLimit { public int PerMinute { get; set; } = 300; }

    /// <summary>Returns an error message for the first invalid value (a negative number), or null when all are fine.</summary>
    public static string? Validate(RateLimitingOptions options)
    {
        (string Name, int Value)[] values =
        [
            ("RateLimiting:Login:PerMinute", options.Login.PerMinute),
            ("RateLimiting:Signup:PerHour", options.Signup.PerHour),
            ("RateLimiting:Writes:PerMinute", options.Writes.PerMinute),
            ("RateLimiting:Reads:PerMinute", options.Reads.PerMinute),
        ];
        foreach (var (name, value) in values)
            if (value < 0) return $"{name} must be 0 (off) or more.";
        return null;
    }
}
