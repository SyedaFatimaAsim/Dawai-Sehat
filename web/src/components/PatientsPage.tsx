import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../api";
import type { Patient } from "../types";
import { EmptyState, Loading } from "./Feedback";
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
      <div className="page-head">
        <h2>Patients</h2>
        <label className="inline">
          <input type="checkbox" checked={showArchived} onChange={(e) => setShowArchived(e.target.checked)} />
          Show archived
        </label>
      </div>
      <FormError error={error} />
      {patients === null && !error && <Loading what="patients" />}
      {patients?.length === 0 && <EmptyState>No patients yet. Add the first one below.</EmptyState>}
      <ul className="list">
        {patients?.map((patient) => (
          <li key={patient.id}>
            <div className="card-head">
              <button className="link card-title" onClick={() => onOpenPatient(patient.id)}>{patient.name}</button>
              {!patient.isActive && <span className="badge badge-archived">Archived</span>}
            </div>
            <div className="muted">{patient.whatsappNumber}</div>
            {!patient.isActive && (
              <div className="actions">
                <button disabled={busy} onClick={() => restore(patient)} aria-label={`Restore ${patient.name}`}>Restore</button>
              </div>
            )}
          </li>
        ))}
      </ul>
      <PatientForm onCreated={load} />
    </section>
  );
}
