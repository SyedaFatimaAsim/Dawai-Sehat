using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DawaiSehat.Prescription.Tests.Health;

// Fast tests: the database is a dummy address nobody listens on.
public class HealthEndpointTests
{
    // Port 1 refuses connections at once. Not a real secret or server.
    private const string UnreachableDb = "Host=127.0.0.1;Port=1;Database=prescription_db;Username=dummy;Password=dummy;Timeout=1";

    private static WebApplicationFactory<Program> Create(string environment, string? connectionString) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            b.UseSetting("Jwt:SigningKey", TestApp.NewSigningKey());
            b.UseSetting("Jwt:Issuer", "dummy-issuer");
            b.UseSetting("Jwt:Audience", "dummy-audience");
            if (connectionString is not null) b.UseSetting("ConnectionStrings:prescription-db", connectionString);
        });

    [Fact] // PX-10
    public async Task Live_InProduction_Returns200WithoutNeedingTheDatabase()
    {
        using var factory = Create("Production", UnreachableDb);

        var response = await factory.CreateClient().GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("Healthy");
    }

    [Fact] // PX-11
    public async Task Ready_DatabaseDown_Returns503AndExposesNoDetails()
    {
        using var factory = Create("Production", UnreachableDb);

        var response = await factory.CreateClient().GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Be("Unhealthy");
        body.Should().NotContain("127.0.0.1").And.NotContain("dummy");
    }

    [Fact] // PX-12
    public async Task DevelopmentOnlyEndpoints_InProduction_AreNotFound()
    {
        using var factory = Create("Production", UnreachableDb);
        var client = factory.CreateClient();

        (await client.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/alive")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact] // PX-13
    public async Task Ready_NoDatabaseConfigured_Returns503()
    {
        using var factory = Create("Development", null);

        var response = await factory.CreateClient().GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
