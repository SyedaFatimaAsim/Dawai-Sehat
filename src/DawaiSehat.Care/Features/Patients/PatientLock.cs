using DawaiSehat.Care.Data;
using Microsoft.EntityFrameworkCore;

namespace DawaiSehat.Care.Features.Patients;

/// <summary>One lock for everything that changes a patient or the patient's medicines (edit, archive, medicine add/delete).</summary>
public static class PatientLock
{
    // SELECT ... FOR UPDATE: the next request for the same patient waits here until this transaction ends.
    // The id is a SQL parameter (interpolated string handed to EF, never concatenated).
    public static Task<int> AcquireAsync(CareDbContext db, Guid patientId) =>
        db.Database.ExecuteSqlAsync($"SELECT 1 FROM patients WHERE id = {patientId} FOR UPDATE");
}
