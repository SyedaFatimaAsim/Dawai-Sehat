using System.Text.Json;

namespace DawaiSehat.Care.Messaging;

/// <summary>The real sender (Meta WhatsApp Cloud API). Copied from the Reminder service on purpose, templates only.</summary>
public sealed class MetaWhatsappSender(HttpClient http, ILogger<MetaWhatsappSender> logger) : IWhatsappSender
{
    public async Task SendTemplateAsync(string phoneNumber, TemplateMessage template, CancellationToken cancellationToken)
    {
        var body = new
        {
            messaging_product = "whatsapp",
            to = phoneNumber,
            type = "template",
            template = new
            {
                name = template.Name,
                language = new { code = template.Language },
                components = new[]
                {
                    new
                    {
                        type = "body",
                        parameters = template.BodyParameters.Select(p => new { type = "text", text = p }).ToArray()
                    }
                }
            }
        };

        var response = await http.PostAsJsonAsync("messages", body, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var (code, type, trace) = await ReadSafeErrorFieldsAsync(response, cancellationToken);
            logger.LogError(
                "WhatsApp template send failed: {Status} {Template} code={Code} type={Type} fbtrace_id={Trace}",
                response.StatusCode, template.Name, code, type, trace);
            throw new InvalidOperationException($"WhatsApp template send failed: {response.StatusCode}");
        }

        // No phone number and no parameters in the log (private data).
        logger.LogInformation("WhatsApp template {Template} sent", template.Name);
    }

    // Only error.code, error.type and error.fbtrace_id: the rest of Meta's body can echo the number or patient data.
    private static async Task<(string? Code, string? Type, string? Trace)> ReadSafeErrorFieldsAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var error = doc.RootElement.GetProperty("error");
            return (Field(error, "code"), Field(error, "type"), Field(error, "fbtrace_id"));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, null, null);
        }
    }

    private static string? Field(JsonElement error, string name) =>
        error.TryGetProperty(name, out var value) ? value.ToString() : null;
}
