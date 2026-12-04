namespace DawaiSehat.Care.Domain;

/// <summary>Time zone rules for patients: stored ids are IANA (Asia/Karachi), and the server must know them.</summary>
public static class TimeZones
{
    public const int MaxLength = 64;

    /// <summary>
    /// True for an id the server knows AND that is written the IANA way. Windows ids ("Pakistan Standard Time")
    /// also resolve on a Windows machine, but the Linux server and the dashboard would not agree on them,
    /// so they are not stored. IANA ids contain "/" (Asia/Karachi), except "UTC".
    /// </summary>
    public static bool IsValidId(string id)
    {
        if (id.Length > MaxLength) return false;
        if (id != "UTC" && !id.Contains('/')) return false;
        return Resolves(id);
    }

    /// <summary>Null when the default zone resolves, otherwise a message naming it (used at startup).</summary>
    public static string? CheckDefaultResolves() => CheckResolves(Patient.DefaultTimeZone);

    // Separate method so a test can pass an id that does not exist.
    public static string? CheckResolves(string id) =>
        Resolves(id)
            ? null
            : $"Time zone \"{id}\" is not available on this machine. " +
              "On Linux the image needs the tzdata package (see docs/deployment-handoff.md).";

    private static bool Resolves(string id)
    {
        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }
}
