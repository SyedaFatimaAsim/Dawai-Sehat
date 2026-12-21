using System.Globalization;
using DawaiSehat.Prescription.Features.Embeddings;
using Microsoft.Extensions.Http.Resilience;

namespace DawaiSehat.Prescription.Features.Matching;

public static class MatchingSetup
{
    /// <summary>
    /// Gemini matches when Gemini:ApiKey is set and the reader is not the fake (a fake draft must not cost a real call);
    /// otherwise the spelling-only ScoreMatcher. This chooses the MATCHER only: with a key, the query embeddings of the
    /// retrieval are real Gemini calls even with the fake reader (unless Embeddings:UseFake).
    /// Call after AddEmbeddings, which binds the Gemini options.
    /// </summary>
    public static IServiceCollection AddMedicineMatching(this IServiceCollection services, IConfiguration configuration)
    {
        CheckLowConfidenceThreshold(configuration);
        services.AddSingleton(MatchingBudget.Default);
        services.AddScoped<CandidateRetriever>();
        services.AddScoped<ItemMatcher>();
        services.AddSingleton<ScoreMatcher>();

        if (!configuration.GetValue<bool>("PrescriptionReader:UseFake") && !string.IsNullOrWhiteSpace(configuration["Gemini:ApiKey"]))
        {
            var client = services.AddHttpClient<IMedicineMatcher, GeminiMedicineMatcher>(nameof(GeminiMedicineMatcher));
            // Same limits as the reader client: longer than the 10 second default, one retry at most (attempts cost tokens).
            // The client has its own name, so these settings do not touch the reader or embedding client.
            services.Configure<HttpStandardResilienceOptions>($"{client.Name}-standard", o =>
            {
                o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(EmbeddingSetup.AttemptTimeoutSeconds);
                o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(EmbeddingSetup.TotalTimeoutSeconds);
                o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(EmbeddingSetup.AttemptTimeoutSeconds * 2);
                o.Retry.MaxRetryAttempts = 1;
            });
        }
        else
        {
            services.AddSingleton<IMedicineMatcher>(sp => sp.GetRequiredService<ScoreMatcher>());
        }
        return services;
    }

    // Fails at start: a typo here would otherwise silently show uncertain matches as certain.
    private static void CheckLowConfidenceThreshold(IConfiguration configuration)
    {
        var text = configuration["Prescriptions:LowConfidenceThreshold"];
        if (string.IsNullOrWhiteSpace(text)) return; // MatchSafety.DefaultLowConfidenceThreshold is used
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !(value >= 0 && value <= 1))
        {
            throw new InvalidOperationException("Prescriptions:LowConfidenceThreshold must be a number from 0 to 1, for example 0.7.");
        }
    }
}
