using DawaiSehat.Prescription.Data;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Prescription.Features.Prescriptions;

public record PrescriptionSummary(Guid Id, string Status, DateTime CreatedAt, DateTime? ConfirmedAt);

public static class PrescriptionEndpoints
{
    public static void MapPrescriptions(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/prescriptions").RequireAuthorization();
        group.MapGet("/", ListMine);
    }

    // Only the caller's own prescriptions, newest first. The list is empty until upload is built.
    private static async Task<IResult> ListMine(HttpContext http, PrescriptionDbContext db, CancellationToken ct)
    {
        if (CurrentCaregiver.Id(http.User) is not { } caregiverId) return Results.Unauthorized();

        var items = await db.Prescriptions
            .Where(p => p.CaregiverId == caregiverId)
            .OrderByDescending(p => p.CreatedAt)
            .Select(p => new PrescriptionSummary(p.Id, p.Status.ToString(), p.CreatedAt, p.ConfirmedAt))
            .ToListAsync(ct);
        return Results.Ok(items);
    }
}
