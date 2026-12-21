using DawaiSehat.Prescription.Features.Extraction;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Prescription.Tests.Extraction;

public class ReaderSetupTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings, string environment = "Development")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        services.Configure<Features.Embeddings.GeminiOptions>(config.GetSection("Gemini"));
        services.AddPrescriptionReader(config, new Env(environment));
        return services.BuildServiceProvider();
    }

    [Fact] // PX-127
    public void NoKeyAndNoFake_RegistersNoReader()
    {
        using var provider = Build([]);

        provider.GetService<IPrescriptionReader>().Should().BeNull();
    }

    [Fact] // PX-128
    public void UseFake_RegistersTheFakeReader()
    {
        using var provider = Build(new() { ["PrescriptionReader:UseFake"] = "true" });

        provider.GetRequiredService<IPrescriptionReader>().Should().BeOfType<FakePrescriptionReader>();
    }

    [Fact] // PX-129
    public void ApiKey_RegistersTheGeminiReader_WithALongerTimeout()
    {
        using var provider = Build(new() { ["Gemini:ApiKey"] = "fake-key" });

        provider.GetRequiredService<IPrescriptionReader>().Should().BeOfType<GeminiPrescriptionReader>();
        var options = provider.GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>().Get("IPrescriptionReader-standard");
        options.AttemptTimeout.Timeout.Should().Be(TimeSpan.FromSeconds(60));
        options.TotalRequestTimeout.Timeout.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Fact] // PX-130
    public void UseFake_InProduction_IsRefused()
    {
        var act = () => Build(new() { ["PrescriptionReader:UseFake"] = "true" }, environment: "Production");

        act.Should().Throw<InvalidOperationException>().WithMessage("*PrescriptionReader:UseFake*Production*");
    }

    [Fact] // PX-131
    public async Task FakeReader_IsDeterministic_AndReturnsThreeMedicines()
    {
        var reader = new FakePrescriptionReader();

        var first = await reader.ReadAsync([1], "image/jpeg", default);
        var second = await reader.ReadAsync([2, 3], "image/png", default);

        first.Items.Should().HaveCount(3).And.Equal(second.Items);
        first.Model.Should().Be("fake-reader");
        first.Items[0].Name.Should().Be("Metformin");
        first.Items[2].Strength.Should().BeNull();
    }
}
