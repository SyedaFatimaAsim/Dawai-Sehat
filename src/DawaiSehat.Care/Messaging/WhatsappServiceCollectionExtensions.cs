using Microsoft.Extensions.Options;

namespace DawaiSehat.Care.Messaging;

public static class WhatsappServiceCollectionExtensions
{
    /// <summary>
    /// Registers the WhatsApp settings, the two caregiver templates and the sender: fake when WhatsApp:UseFake is true
    /// (the default), Meta otherwise. With UseFake=false a missing Meta setting stops the app at start.
    /// </summary>
    public static void AddCareWhatsapp(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WhatsappOptions>()
            .Bind(configuration.GetSection("WhatsApp"))
            .Validate(o => WhatsappOptions.Validate(o) is null, WhatsappOptions.Validate(new WhatsappOptions { UseFake = false }) ?? "")
            .ValidateOnStart();
        services.AddSingleton<WhatsappTemplates>();

        if (configuration.GetValue("WhatsApp:UseFake", true))
        {
            services.AddSingleton<IWhatsappSender, FakeWhatsappSender>();
            return;
        }

        services.AddHttpClient<IWhatsappSender, MetaWhatsappSender>((sp, client) =>
        {
            var opt = sp.GetRequiredService<IOptions<WhatsappOptions>>().Value;
            client.BaseAddress = new Uri($"https://graph.facebook.com/{opt.ApiVersion}/{opt.PhoneNumberId}/");
            // The default is 100 seconds: a hanging Meta call would block the consumer and the retry job for that long.
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", opt.Token);
        });
    }
}
