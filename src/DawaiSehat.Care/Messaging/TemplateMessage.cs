namespace DawaiSehat.Care.Messaging;

/// <summary>
/// A WhatsApp template (pre-approved message). Name and Language must match WhatsApp Manager exactly.
/// BodyParameters fill {{1}}, {{2}}, ... in order. (Copied from the Reminder service on purpose.)
/// </summary>
public record TemplateMessage(string Name, string Language, IReadOnlyList<string> BodyParameters);
