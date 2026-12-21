using DawaiSehat.Prescription.Features.Embeddings;
using Microsoft.Extensions.Http.Resilience;

namespace DawaiSehat.Prescription.Features.Extraction;

public static class ReaderSetup
{
    /// <summary>
    /// PrescriptionReader:UseFake=true gives the fake reader (refused in Production: it ignores the photo);
    /// otherwise a Gemini:ApiKey gives the Gemini reader; with neither, NO reader is registered
    /// (the service still starts; an upload then answers 503 before it stores anything).
    /// Call after AddEmbeddings, which binds the Gemini options.
    /// </summary>
    public static IServiceCollection AddPrescriptionReader(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        if (configuration.GetValue<bool>("PrescriptionReader:UseFake"))
        {
            if (environment.IsProduction())
            {
                throw new InvalidOperationException("PrescriptionReader:UseFake=true is not allowed in Production. Remove the setting, or set Gemini:ApiKey for the real reader.");
            }
            services.AddSingleton<IPrescriptionReader, FakePrescriptionReader>();
        }
        else if (!string.IsNullOrWhiteSpace(configuration["Gemini:ApiKey"]))
        {
            var client = services.AddHttpClient<IPrescriptionReader, GeminiPrescriptionReader>();

            // Same idea as the embedding client: a photo can take longer than the 10 second default. One retry at most,
            // because every attempt costs tokens.
            services.Configure<HttpStandardResilienceOptions>($"{client.Name}-standard", o =>
            {
                o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(EmbeddingSetup.AttemptTimeoutSeconds);
                o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(EmbeddingSetup.TotalTimeoutSeconds);
                o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(EmbeddingSetup.AttemptTimeoutSeconds * 2);
                o.Retry.MaxRetryAttempts = 1;
            });
        }
        return services;
    }
}
