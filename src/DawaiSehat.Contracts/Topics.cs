namespace DawaiSehat.Contracts;

/// <summary>
/// Kafka topic names, written once so the service that sends and the service that reads can never disagree.
/// (Plain constants, no logic: this project holds only data shapes.)
/// </summary>
public static class Topics
{
    /// <summary>Patient events. Message key = patient id.</summary>
    public const string Patients = "care.patients";

    /// <summary>Medicine schedule events. Message key = patient id.</summary>
    public const string Medications = "care.medications";

    /// <summary>Dose events from the Reminder service (DoseMissed, DoseTaken, PatientUnwell). Message key = patient id.</summary>
    public const string Doses = "doses";
}
