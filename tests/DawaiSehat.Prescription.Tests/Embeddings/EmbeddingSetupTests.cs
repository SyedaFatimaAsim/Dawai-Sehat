using DawaiSehat.Prescription.Features.Embeddings;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DawaiSehat.Prescription.Tests.Embeddings;

public class EmbeddingSetupTests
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
        // The same default as ServiceDefaults gives every HTTP client.
        services.ConfigureHttpClientDefaults(http => http.AddStandardResilienceHandler());
        services.AddEmbeddings(config, new Env(environment));
        return services.BuildServiceProvider();
    }

    [Fact] // PX-81
    public void NoKeyAndNoFake_RegistersNoGenerator_AndStartsFine()
    {
        using var provider = Build([]);

        provider.GetService<IEmbeddingGenerator<string, Embedding<float>>>().Should().BeNull();
    }

    [Fact] // PX-82
    public void UseFake_RegistersTheFakeGenerator()
    {
        using var provider = Build(new() { ["Embeddings:UseFake"] = "true" });

        provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>().Should().BeOfType<FakeEmbeddingGenerator>();
    }

    [Fact] // PX-83
    public void ApiKey_RegistersTheGeminiGenerator_WithItsModelId()
    {
        using var provider = Build(new() { ["Gemini:ApiKey"] = "fake-key", ["Gemini:EmbeddingModel"] = "my-model" });

        var generator = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

        generator.Should().BeOfType<GeminiEmbeddingGenerator>();
        generator.GetService<EmbeddingGeneratorMetadata>()!.DefaultModelId.Should().Be("my-model");
    }

    [Fact] // PX-84
    public void UseFake_InProduction_IsRefusedWithAClearMessage()
    {
        var act = () => Build(new() { ["Embeddings:UseFake"] = "true" }, environment: "Production");

        act.Should().Throw<InvalidOperationException>().WithMessage("*Embeddings:UseFake*Production*");
    }

    [Fact] // PX-85
    public void ApiKeyWithLineBreak_IsTrimmed()
    {
        using var provider = Build(new() { ["Gemini:ApiKey"] = "fake-key\n" });

        provider.GetRequiredService<IOptions<GeminiOptions>>().Value.ApiKey.Should().Be("fake-key");
    }

    [Fact] // PX-86
    public void GeminiClient_HasALongerAttemptTimeoutThanTheDefault()
    {
        using var provider = Build(new() { ["Gemini:ApiKey"] = "fake-key" });

        var options = provider.GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>()
            .Get("IEmbeddingGenerator<string, Embedding<float>>-standard"); // the typed client name plus "-standard"

        options.AttemptTimeout.Timeout.Should().Be(TimeSpan.FromSeconds(EmbeddingSetup.AttemptTimeoutSeconds));
        options.TotalRequestTimeout.Timeout.Should().BeGreaterThan(options.AttemptTimeout.Timeout);
    }
}
