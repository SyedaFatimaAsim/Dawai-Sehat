using System.Security.Claims;
using DawaiSehat.Care.Features.Patients;
using FluentAssertions;

namespace DawaiSehat.Care.Tests.Patients;

// Test plan: CA-29. Fast tests, no Docker.
public class CurrentCaregiverTests
{
    [Fact] // CA-29
    public void Id_NoSubClaim_ReturnsNull()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());

        CurrentCaregiver.Id(principal).Should().BeNull();
    }

    [Fact] // CA-29
    public void Id_SubIsNotAGuid_ReturnsNull()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "not-a-guid")]));

        CurrentCaregiver.Id(principal).Should().BeNull();
    }

    [Fact] // CA-29
    public void Id_SubIsAGuid_ReturnsIt()
    {
        var id = Guid.NewGuid();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", id.ToString())]));

        CurrentCaregiver.Id(principal).Should().Be(id);
    }
}
