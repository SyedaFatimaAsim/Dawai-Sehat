using System.Globalization;
using DawaiSehat.Care.Domain;
using DawaiSehat.Contracts;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Data.Outbox;

/// <summary>Builds the "all current medicines" list for a MedicationScheduleChanged event.</summary>
public static class MedicationSnapshots
{
    /// <summary>
    /// The patient's medicines as saved now, without <paramref name="excludeMedicationId"/> (the one being deleted)
    /// and plus <paramref name="added"/> (the one being created, not saved yet).
    /// </summary>
    public static async Task<List<MedicationSnapshot>> BuildAsync(
        CareDbContext db, Guid patientId, Medication? added = null, Guid? excludeMedicationId = null)
    {
        var saved = await db.Medications
            .AsNoTracking()
            .Include(m => m.Schedules)
            .Where(m => m.PatientId == patientId && m.Id != excludeMedicationId)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync();

        if (added is not null) saved.Add(added);
        return saved.Select(ToSnapshot).ToList();
    }

    private static MedicationSnapshot ToSnapshot(Medication m) =>
        new(m.Id, m.Name, m.Strength, m.DoseQuantity, m.Instructions, m.StartDate, m.EndDate,
            m.Schedules
                .OrderBy(s => s.TimeOfDay)
                .Select(s => new ScheduleSnapshot(
                    s.TimeOfDay.ToString("HH:mm", CultureInfo.InvariantCulture),
                    s.DaysOfWeek.Select(d => (int)d).ToList()))
                .ToList());
}
