using System.Security.Claims;

namespace DawaiSehat.Prescription.Features.Prescriptions;

/// <summary>
/// The ONLY way endpoints learn who is calling. The id comes from the "sub" claim of the verified token,
/// never from the request body or URL, so a caregiver cannot act as someone else.
/// </summary>
public static class CurrentCaregiver
{
    /// <summary>The caregiver id from the token, or null if the claim is missing or not a Guid.</summary>
    public static Guid? Id(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue("sub"), out var id) ? id : null;
}
