using System.Net;
using DawaiSehat.Care.Tests.Auth;
using DawaiSehat.Care.Tests.Integration;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DawaiSehat.Care.Tests.Health;

// Test plan: OPS-16. Needs Docker (real PostgreSQL).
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
            b.UseSetting("Jwt:SigningKey", CareTestApp.NewSigningKey());
            b.UseSetting("Jwt:Issuer", "dummy-issuer");
            b.UseSetting("Jwt:Audience", "dummy-audience");
            b.UseSetting("ConnectionStrings:care-db", connectionString);
        });

        var response = await factory.CreateClient().GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("Healthy");
    }
}
