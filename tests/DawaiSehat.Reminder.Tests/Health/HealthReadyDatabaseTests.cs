using System.Net;
using DawaiSehat.Reminder.Tests.Integration;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DawaiSehat.Reminder.Tests.Health;

// Test plan: OPS-06. Needs Docker (real PostgreSQL).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class HealthReadyDatabaseTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Ready_DatabaseReachable_Returns200()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("WhatsApp:UseFake", "true");
            b.UseSetting("ConnectionStrings:reminder-db", connectionString);
        });

        var response = await factory.CreateClient().GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("Healthy");
    }
}
