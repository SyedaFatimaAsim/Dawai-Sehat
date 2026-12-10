namespace DawaiSehat.Care.Messaging;

/// <summary>Used when WhatsApp:UseFake is true: sends nothing, so the app runs without Meta.</summary>
public sealed class FakeWhatsappSender(ILogger<FakeWhatsappSender> logger) : IWhatsappSender
{
    public Task SendTemplateAsync(string phoneNumber, TemplateMessage template, CancellationToken cancellationToken)
    {
        // Name and count only: the number and the parameters (names, medicines) are private data.
        logger.LogInformation("FakeWhatsappSender: template {Template} with {Count} parameters",
            template.Name, template.BodyParameters.Count);
        return Task.CompletedTask;
    }
}
