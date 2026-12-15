import { FormEvent, useState } from "react";
import { api } from "../api";
import type { Patient } from "../types";
import { FormError } from "./FormError";

// Edit name, language and time zone. The WhatsApp number is shown by the page and cannot be changed.
export function PatientEditForm({
  patient,
  onSaved,
  onCancel,
}: {
  patient: Patient;
  onSaved: () => void;
  onCancel: () => void;
}) {
  const [name, setName] = useState(patient.name);
  const [language, setLanguage] = useState<"ur" | "en">(patient.language);
  const [timeZone, setTimeZone] = useState(patient.timeZone);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api.updatePatient(patient.id, {
        name,
        language,
        timeZone: timeZone.trim() === "" ? undefined : timeZone.trim(),
      });
      onSaved();
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  }

  return (
    <form onSubmit={submit}>
      <h3>Edit patient</h3>
      <label>
        Patient name
        <input value={name} onChange={(e) => setName(e.target.value)} required />
      </label>
      <label>
        Language of the reminders
        <select value={language} onChange={(e) => setLanguage(e.target.value as "ur" | "en")}>
          <option value="ur">Urdu (Roman Urdu)</option>
          <option value="en">English</option>
        </select>
      </label>
      <label>
        Time zone (changes apply to future doses only)
        <input value={timeZone} onChange={(e) => setTimeZone(e.target.value)} placeholder="Asia/Karachi" />
      </label>
      <FormError error={error} />
      <div className="actions">
        <button type="submit" className="primary" disabled={busy} aria-busy={busy}>Save</button>
        <button type="button" onClick={onCancel}>Cancel</button>
      </div>
    </form>
  );
}
