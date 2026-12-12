import { useCallback, useEffect, useState } from "react";
import { api } from "../api";
import type { Medication, Patient } from "../types";
import { FormError } from "./FormError";
import { MedicationForm } from "./MedicationForm";
import { MedicationList } from "./MedicationList";

export function PatientDetailPage({ patientId, onBack }: { patientId: string; onBack: () => void }) {
  const [patient, setPatient] = useState<Patient | null>(null);
  const [medications, setMedications] = useState<Medication[] | null>(null);
  const [error, setError] = useState<unknown>(null);

  const load = useCallback(async () => {
    try {
      const [loadedPatient, loadedMedications] = await Promise.all([
        api.getPatient(patientId),
        api.listMedications(patientId),
      ]);
      setPatient(loadedPatient);
      setMedications(loadedMedications);
      setError(null);
    } catch (e) {
      setError(e);
    }
  }, [patientId]);

  useEffect(() => {
    load();
  }, [load]);

  return (
    <section>
      <button className="link" onClick={onBack}>&larr; All patients</button>
      <FormError error={error} />
      {patient && (
        <>
          <h2>{patient.name}</h2>
          <p className="muted">
            {patient.whatsappNumber} &middot; {patient.language === "ur" ? "Urdu" : "English"} &middot; {patient.timeZone}
          </p>
        </>
      )}
      <h3>Medicines</h3>
      {medications && <MedicationList patientId={patientId} medications={medications} onChanged={load} />}
      <MedicationForm patientId={patientId} onCreated={load} />
    </section>
  );
}
