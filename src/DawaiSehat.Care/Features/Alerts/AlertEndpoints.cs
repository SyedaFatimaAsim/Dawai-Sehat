using System.Security.Claims;
using DawaiSehat.Care.Data;
using DawaiSehat.Care.Features.Patients;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Alerts;

public static class AlertEndpoints
{
    public const int DefaultTake = 50;
    public const int MaxTake = 100;

    public static void MapAlerts(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/alerts").RequireAuthorization();
        group.MapGet("/", List);
        group.MapPost("/{id:guid}/seen", MarkSeen);
    }

    // Never log names, medicines or numbers in these handlers.
    private static async Task<IResult> List(
        ClaimsPrincipal principal, CareDbContext db, bool? unseenOnly = null, int? take = null)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);

        // Filter by owner in the query itself, so other caregivers' alerts are never loaded.
        var query = from a in db.CaregiverAlerts.AsNoTracking()
                    join p in db.Patients on a.PatientId equals p.Id
                    where a.CaregiverId == caregiverId && (unseenOnly != true || a.SeenAt == null)
                    orderby a.CreatedAt descending, a.Id descending
                    select new AlertResponse(
                        a.Id, a.PatientId, p.Name, a.Type, a.DoseId, a.ScheduledAt, a.Medicines,
                        a.CreatedAt, a.SeenAt, a.WhatsappSentAt != null);

        return Results.Ok(await query.Take(limit).ToListAsync());
    }

    private static async Task<IResult> MarkSeen(Guid id, ClaimsPrincipal principal, CareDbContext db, TimeProvider clock)
    {
        if (CurrentCaregiver.Id(principal) is not { } caregiverId) return Results.Unauthorized();

        // Sets seen_at only while it is still empty, so calling it twice keeps the first time (idempotent).
        var now = clock.GetUtcNow();
        var changed = await db.CaregiverAlerts
            .Where(a => a.Id == id && a.CaregiverId == caregiverId && a.SeenAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.SeenAt, now));
        if (changed == 1) return Results.NoContent();

        // Nothing changed: either already seen (fine) or not this caregiver's alert / no such alert (404, same answer).
        var exists = await db.CaregiverAlerts.AnyAsync(a => a.Id == id && a.CaregiverId == caregiverId);
        return exists ? Results.NoContent() : Results.NotFound(new { error = "Alert not found." });
    }
}

/// <summary>What the dashboard shows. No caregiver id (it is always the caller) and no phone numbers.</summary>
public record AlertResponse(
    Guid Id,
    Guid PatientId,
    string PatientName,
    string Type,
    Guid? DoseId,
    DateTimeOffset? ScheduledAt,
    string? Medicines,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SeenAt,
    bool WhatsappSent);
