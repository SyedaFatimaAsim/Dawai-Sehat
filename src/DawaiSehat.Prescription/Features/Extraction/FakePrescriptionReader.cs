using DawaiSehat.Prescription.Domain;

namespace DawaiSehat.Prescription.Features.Extraction;

/// <summary>
/// A reader without any AI service, for tests and for working without a Gemini key (PrescriptionReader:UseFake=true).
/// It ignores the photo and always returns the same three medicines. Tests that need a failure or a strange
/// result register their own IPrescriptionReader instead.
/// </summary>
public sealed class FakePrescriptionReader : IPrescriptionReader
{
    public const string Model = "fake-reader";

    public string ModelName => Model;

    public Task<ReaderResult> ReadAsync(byte[] image, string contentType, CancellationToken cancellationToken)
    {
        List<ExtractedMedicine> items =
        [
            new("Metformin", "500 mg", "1 tablet", 2, "30 days", ExtractedMedicineCleaner.AfterFood),
            new("Amlodipine", "5 mg", "1 tablet", 1),
            new("Panadol"), // only a name: the other fields stay null, as for a blurry line
        ];
        return Task.FromResult(new ReaderResult(items, Model, 0, 0));
    }
}
