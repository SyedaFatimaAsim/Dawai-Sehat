import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../api";
import type { Patient } from "../types";
import { FormError } from "./FormError";
import { PatientForm } from "./PatientForm";

export function PatientsPage({ onOpenPatient }: { onOpenPatient: (patientId: string) => void }) {
  const [patients, setPatients] = useState<Patient[] | null>(null);
  const [showArchived, setShowArchived] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  // Counts the list requests. An answer is used only if no newer request was started meanwhile,
  // so a slow answer for "archived hidden" can never overwrite the newer "archived shown" list.
  const latestRequest = useRef(0);

  const load = useCallback(async () => {
    const requestNumber = ++latestRequest.current;
    try {
      const loaded = await api.listPatients(showArchived);
      if (requestNumber !== latestRequest.current) return;
      setPatients(loaded);
      setError(null);
    } catch (e) {
      if (requestNumber !== latestRequest.current) return;
      setError(e);
    }
  }, [showArchived]);

  useEffect(() => {
    load();
  }, [load]);

  async function restore(patient: Patient) {
    setError(null);
    setBusy(true);
    try {
      await api.restorePatient(patient.id);
      await load();
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  }

  return (
    <section>
      <h2>Patients</h2>
      <label className="inline">
        <input type="checkbox" checked={showArchived} onChange={(e) => setShowArchived(e.target.checked)} />
        Show archived
      </label>
      <FormError error={error} />
      {patients?.length === 0 && <p>No patients yet. Add the first one below.</p>}
      <ul className="list">
        {patients?.map((patient) => (
          <li key={patient.id}>
            <button className="link" onClick={() => onOpenPatient(patient.id)}>{patient.name}</button>
            <span className="muted"> {patient.whatsappNumber}</span>
            {!patient.isActive && (
              <>
                {" "}<strong>Archived</strong>{" "}
                <button disabled={busy} onClick={() => restore(patient)} aria-label={`Restore ${patient.name}`}>Restore</button>
              </>
            )}
          </li>
        ))}
      </ul>
      <PatientForm onCreated={load} />
    </section>
  );
}
