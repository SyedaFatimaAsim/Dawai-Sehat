import { useCallback, useEffect, useState } from "react";
import { api } from "../api";
import type { Patient } from "../types";
import { FormError } from "./FormError";
import { PatientForm } from "./PatientForm";

export function PatientsPage({ onOpenPatient }: { onOpenPatient: (patientId: string) => void }) {
  const [patients, setPatients] = useState<Patient[] | null>(null);
  const [error, setError] = useState<unknown>(null);

  const load = useCallback(async () => {
    try {
      setPatients(await api.listPatients());
      setError(null);
    } catch (e) {
      setError(e);
    }
  }, []);

  useEffect(() => {
    load();
  }, [load]);

  return (
    <section>
      <h2>Patients</h2>
      <FormError error={error} />
      {patients?.length === 0 && <p>No patients yet. Add the first one below.</p>}
      <ul className="list">
        {patients?.map((patient) => (
          <li key={patient.id}>
            <button className="link" onClick={() => onOpenPatient(patient.id)}>{patient.name}</button>
            <span className="muted"> {patient.whatsappNumber}</span>
          </li>
        ))}
      </ul>
      <PatientForm onCreated={load} />
    </section>
  );
}
