using Microsoft.AspNetCore.Identity;

namespace DawaiSehat.Care.Domain;

/// <summary>
/// A caregiver who logs in to the dashboard. Identity gives us Id, Email, PasswordHash, lockout fields and more;
/// we only add what Dawai Sehat needs. The password itself is never stored, only its hash.
/// </summary>
public class Caregiver : IdentityUser<Guid>
{
    // Identity also has a PhoneNumber column. We do not use it (it stays empty); WhatsappNumber below is ours.

    public string Name { get; set; } = "";

    /// <summary>The caregiver's own WhatsApp number (92XXXXXXXXXX), used later for missed-dose alerts.</summary>
    public string WhatsappNumber { get; set; } = "";
}
