import { FormEvent, useState } from "react";
import { api } from "../api";
import { FormError } from "./FormError";

export function PatientForm({ onCreated }: { onCreated: () => void }) {
  const [name, setName] = useState("");
  const [whatsappNumber, setWhatsappNumber] = useState("");
  const [language, setLanguage] = useState<"ur" | "en">("ur");
  const [timeZone, setTimeZone] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api.createPatient({
        name,
        whatsappNumber,
        language,
        timeZone: timeZone.trim() === "" ? undefined : timeZone.trim(),
      });
      setName("");
      setWhatsappNumber("");
      setTimeZone("");
      onCreated();
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  }

  return (
    <form onSubmit={submit}>
      <h3>Add a patient</h3>
      <label>
        Patient name
        <input value={name} onChange={(e) => setName(e.target.value)} required />
      </label>
      <label>
        Patient WhatsApp number
        <span className="hint">Country code first, digits only, for example 92XXXXXXXXXX.</span>
        <input
          value={whatsappNumber}
          onChange={(e) => setWhatsappNumber(e.target.value)}
          placeholder="92XXXXXXXXXX"
          required
        />
      </label>
      <label>
        Language of the reminders
        <select value={language} onChange={(e) => setLanguage(e.target.value as "ur" | "en")}>
          <option value="ur">Urdu (Roman Urdu)</option>
          <option value="en">English</option>
        </select>
      </label>
      <label>
        Time zone (optional, default Asia/Karachi)
        <input value={timeZone} onChange={(e) => setTimeZone(e.target.value)} placeholder="Asia/Karachi" />
      </label>
      <FormError error={error} />
      <button type="submit" className="primary" disabled={busy} aria-busy={busy}>Add patient</button>
    </form>
  );
}
