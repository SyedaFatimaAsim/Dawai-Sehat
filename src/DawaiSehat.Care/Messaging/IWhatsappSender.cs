namespace DawaiSehat.Care.Messaging;

/// <summary>Sends an approved template. Care sends nothing else (caregiver alerts are always templates).</summary>
public interface IWhatsappSender
{
    /// <summary>Throws when the message could not be sent.</summary>
    Task SendTemplateAsync(string phoneNumber, TemplateMessage template, CancellationToken cancellationToken);
}
