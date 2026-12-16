using System.Net;
using DawaiSehat.Prescription.Tests.Integration;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DawaiSehat.Prescription.Tests.Health;

// Needs Docker (real PostgreSQL).
[Collection("postgres")]
[Trait("Category", "Integration")]
public class HealthReadyDatabaseTests(PostgresFixture postgres)
{
    [Fact] // PX-14
    public async Task Ready_DatabaseReachable_Returns200()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("Jwt:SigningKey", TestApp.NewSigningKey());
            b.UseSetting("Jwt:Issuer", "dummy-issuer");
            b.UseSetting("Jwt:Audience", "dummy-audience");
            b.UseSetting("ConnectionStrings:prescription-db", connectionString);
        });

        var response = await factory.CreateClient().GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("Healthy");
    }
}
