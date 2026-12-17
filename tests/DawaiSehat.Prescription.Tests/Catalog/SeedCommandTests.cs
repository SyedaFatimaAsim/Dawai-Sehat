using DawaiSehat.Prescription.Domain;
using DawaiSehat.Prescription.Features.Catalog;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace DawaiSehat.Prescription.Tests.Catalog;

public class SeedCommandTests
{
    [Fact] // PX-95
    public void BothFlagsMessage_SaysToRunMigrateFirst()
    {
        SeedCommand.BothFlagsMessage.Should().Contain("--migrate").And.Contain("--seed-catalog").And.Contain("not both");
    }
}
