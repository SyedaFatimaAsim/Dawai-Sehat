namespace DawaiSehat.Prescription.Features.Prescriptions;

/// <summary>A photo that passed all upload rules. ContentType is exactly "image/jpeg" or "image/png".</summary>
public sealed record ValidatedImage(byte[] Bytes, string ContentType);

public sealed record UploadError(int Status, string Message);

/// <summary>
/// What a prescription photo must look like. The declared content type is not enough (a client can write anything),
/// so the first bytes of the file must also match the type.
/// </summary>
public static class UploadRules
{
    public const int MaxImageBytes = 5 * 1024 * 1024;

    private static readonly byte[] JpegStart = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] PngStart = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Checks that need no file content: present, not empty, not too big, allowed content type.</summary>
    public static UploadError? CheckHeader(IFormFile? file)
    {
        if (file is null) return new UploadError(StatusCodes.Status400BadRequest, "Send the photo in the form field \"file\".");
        if (file.Length == 0) return new UploadError(StatusCodes.Status400BadRequest, "The file is empty.");
        if (file.Length > MaxImageBytes) return new UploadError(StatusCodes.Status413PayloadTooLarge, "The photo is larger than 5 MB.");
        if (CanonicalContentType(file.ContentType) is null) return new UploadError(StatusCodes.Status415UnsupportedMediaType, "Only image/jpeg and image/png are accepted.");
        return null;
    }

    /// <summary>"image/jpeg" or "image/png" (case and parameters ignored), otherwise null.</summary>
    public static string? CanonicalContentType(string? contentType)
    {
        var type = (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        return type is "image/jpeg" or "image/png" ? type : null;
    }

    public static bool MagicBytesMatch(byte[] bytes, string canonicalContentType) =>
        bytes.AsSpan().StartsWith(canonicalContentType == "image/png" ? PngStart : JpegStart);
}
