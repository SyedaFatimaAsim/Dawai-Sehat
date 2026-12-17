using Microsoft.Extensions.AI;
using Microsoft.Extensions.Http.Resilience;

namespace DawaiSehat.Prescription.Features.Embeddings;

public static class EmbeddingSetup
{
    /// <summary>One batch of 50 to 100 texts can take longer than the 10 second default of the shared resilience handler.</summary>
    public const int AttemptTimeoutSeconds = 60;
    public const int TotalTimeoutSeconds = 120;

    /// <summary>
    /// Embeddings:UseFake=true gives the fake generator (refused in Production: its vectors know spelling, not meaning);
    /// otherwise a Gemini:ApiKey gives the Gemini generator; with neither, NO generator is registered
    /// (the service still starts; seeding then skips the embeddings).
    /// </summary>
    public static IServiceCollection AddEmbeddings(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.Configure<GeminiOptions>(configuration.GetSection("Gemini"));
        services.PostConfigure<GeminiOptions>(o => o.ApiKey = (o.ApiKey ?? "").Trim());

        if (configuration.GetValue<bool>("Embeddings:UseFake"))
        {
            if (environment.IsProduction())
            {
                throw new InvalidOperationException("Embeddings:UseFake=true is not allowed in Production. Remove the setting, or set Gemini:ApiKey for real embeddings.");
            }
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>, FakeEmbeddingGenerator>();
        }
        else if (!string.IsNullOrWhiteSpace(configuration["Gemini:ApiKey"]))
        {
            var client = services.AddHttpClient<IEmbeddingGenerator<string, Embedding<float>>, GeminiEmbeddingGenerator>();

            // ServiceDefaults gives every HTTP client a standard resilience handler (10 s per attempt). Its settings are named
            // "<client name>-standard", so they can be raised for this client only. The circuit breaker window must be at least
            // twice the attempt timeout, and the total timeout must be longer than one attempt.
            services.Configure<HttpStandardResilienceOptions>($"{client.Name}-standard", o =>
            {
                o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(AttemptTimeoutSeconds);
                o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(TotalTimeoutSeconds);
                o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(AttemptTimeoutSeconds * 2);
            });
        }
        return services;
    }
}
