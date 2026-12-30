import { useCallback, useEffect, useState } from "react";
import { api } from "../api";
import type { Medication, Patient } from "../types";
import { AdherenceSection } from "./AdherenceSection";
import { Loading } from "./Feedback";
import { FormError } from "./FormError";
import { MedicationForm } from "./MedicationForm";
import { MedicationList } from "./MedicationList";
import { PatientEditForm } from "./PatientEditForm";

export function PatientDetailPage({ patientId, onBack }: { patientId: string; onBack: () => void }) {
  const [patient, setPatient] = useState<Patient | null>(null);
  const [medications, setMedications] = useState<Medication[] | null>(null);
  const [editing, setEditing] = useState(false);
  const [busy, setBusy] = useState(false);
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

  async function archive(current: Patient) {
    if (!window.confirm(`Archive ${current.name}? Reminders will stop. You can restore the patient later.`)) return;
    await change(() => api.archivePatient(current.id));
  }

  async function change(action: () => Promise<unknown>) {
    setBusy(true);
    setError(null);
    try {
      await action();
      await load();
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  }

  return (
    <section>
      <button className="link" onClick={onBack}>&larr; All patients</button>
      <FormError error={error} />
      {patient === null && !error && <Loading what="patient" />}
      {patient && (
        <>
          <h2>{patient.name}</h2>
          {!patient.isActive && <p className="notice"><strong>Archived</strong> - no reminders are sent.</p>}
          <p className="muted">
            {patient.whatsappNumber} &middot; {patient.language === "ur" ? "Urdu" : "English"} &middot; {patient.timeZone}
          </p>
          {editing ? (
            <PatientEditForm
              patient={patient}
              onCancel={() => setEditing(false)}
              onSaved={() => {
                setEditing(false);
                load();
              }}
            />
          ) : (
            <div className="actions">
              <button disabled={busy} onClick={() => setEditing(true)}>Edit</button>
              {patient.isActive ? (
                <button className="danger" disabled={busy} onClick={() => archive(patient)}>Archive</button>
              ) : (
                <button disabled={busy} onClick={() => change(() => api.restorePatient(patient.id))}>Restore</button>
              )}
            </div>
          )}
        </>
      )}
      <h3 className="section-title">Medicines</h3>
      {medications && <MedicationList patientId={patientId} medications={medications} onChanged={load} />}
      {patient?.isActive && <MedicationForm patientId={patientId} onCreated={load} />}
      {patient && !patient.isActive && <p className="muted">Restore the patient to add medicines.</p>}
      {patient && <AdherenceSection key={patientId} patientId={patientId} />}
    </section>
  );
}
