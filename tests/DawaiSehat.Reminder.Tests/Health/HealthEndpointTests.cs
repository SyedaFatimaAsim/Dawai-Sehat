using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DawaiSehat.Reminder.Tests.Health;

// Test plan: OPS-01 to OPS-05. Fast tests: the database is a dummy address nobody listens on.
public class HealthEndpointTests
{
    // Port 1 refuses connections at once; Timeout=1 keeps a slow machine fast too. Not a real secret or server.
    private const string UnreachableDb = "Host=127.0.0.1;Port=1;Database=reminder_db;Username=dummy;Password=dummy;Timeout=1";

    private static WebApplicationFactory<Program> Create(string environment, string? connectionString) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment(environment);
            b.UseSetting("WhatsApp:UseFake", "true");
            if (connectionString is not null) b.UseSetting("ConnectionStrings:reminder-db", connectionString);
        });

    [Fact] // OPS-01
    public async Task Live_InProduction_Returns200WithoutNeedingTheDatabase()
    {
        using var factory = Create("Production", UnreachableDb);

        var response = await factory.CreateClient().GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("Healthy");
    }

    [Fact] // OPS-02
    public async Task Ready_DatabaseDown_Returns503AndExposesNoDetails()
    {
        using var factory = Create("Production", UnreachableDb);

        var response = await factory.CreateClient().GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Be("Unhealthy");
        body.Should().NotContain("127.0.0.1").And.NotContain("dummy");
    }

    [Fact] // OPS-03
    public async Task DevelopmentOnlyEndpoints_InProduction_AreNotFound()
    {
        using var factory = Create("Production", UnreachableDb);
        var client = factory.CreateClient();

        (await client.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/alive")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact] // OPS-04
    public async Task Development_KeepsAliveAndAlsoHasTheProbes()
    {
        using var factory = Create("Development", null);
        var client = factory.CreateClient();

        (await client.GetAsync("/alive")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact] // OPS-05
    public async Task Ready_NoDatabaseConfigured_Returns503()
    {
        using var factory = Create("Development", null);

        var response = await factory.CreateClient().GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }
}
