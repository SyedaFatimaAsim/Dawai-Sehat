import { FormEvent, useState } from "react";
import { api } from "../api";
import type { Instructions } from "../types";
import { FormError } from "./FormError";

const dayNames = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

export function MedicationForm({ patientId, onCreated }: { patientId: string; onCreated: () => void }) {
  const [name, setName] = useState("");
  const [strength, setStrength] = useState("");
  const [doseQuantity, setDoseQuantity] = useState("1");
  const [instructions, setInstructions] = useState<Instructions>("after_food");
  const [times, setTimes] = useState<string[]>(["08:00"]);
  const [days, setDays] = useState<number[]>([1, 2, 3, 4, 5, 6, 7]);
  const [startDate, setStartDate] = useState("");
  const [endDate, setEndDate] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  function changeTime(index: number, value: string) {
    setTimes(times.map((time, i) => (i === index ? value : time)));
  }

  function toggleDay(day: number) {
    setDays(days.includes(day) ? days.filter((d) => d !== day) : [...days, day].sort((a, b) => a - b));
  }

  function reset() {
    setName("");
    setStrength("");
    setDoseQuantity("1");
    setTimes(["08:00"]);
    setDays([1, 2, 3, 4, 5, 6, 7]);
    setStartDate("");
    setEndDate("");
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    setError(null);
    try {
      await api.createMedication(patientId, {
        name,
        strength: strength.trim() === "" ? undefined : strength.trim(),
        doseQuantity: Number(doseQuantity),
        instructions,
        times,
        startDate: startDate === "" ? undefined : startDate,
        endDate: endDate === "" ? undefined : endDate,
        // Every day is the server's default, so only send the days when some are switched off.
        daysOfWeek: days.length === 7 ? undefined : days,
      });
      reset();
      onCreated();
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  }

  return (
    <form onSubmit={submit}>
      <h3>Add a medicine</h3>
      <label>
        Medicine name
        <input value={name} onChange={(e) => setName(e.target.value)} required />
      </label>
      <label>
        Strength (optional)
        <input value={strength} onChange={(e) => setStrength(e.target.value)} placeholder="500 mg" />
      </label>
      <label>
        Dose quantity (tablets per dose)
        <input
          type="number"
          min="0.25"
          max="20"
          step="0.25"
          value={doseQuantity}
          onChange={(e) => setDoseQuantity(e.target.value)}
          required
        />
      </label>
      <label>
        Instructions
        <select value={instructions} onChange={(e) => setInstructions(e.target.value as Instructions)}>
          <option value="before_food">Before food</option>
          <option value="after_food">After food</option>
          <option value="any_time">Any time</option>
        </select>
      </label>

      <fieldset>
        <legend>Times (patient's local time)</legend>
        {times.map((time, index) => (
          <div key={index} className="row">
            <input
              type="time"
              aria-label={`Time ${index + 1}`}
              value={time}
              onChange={(e) => changeTime(index, e.target.value)}
              required
            />
            {times.length > 1 && (
              <button type="button" onClick={() => setTimes(times.filter((_, i) => i !== index))}>Remove time</button>
            )}
          </div>
        ))}
        <button type="button" onClick={() => setTimes([...times, "20:00"])}>Add time</button>
      </fieldset>

      <fieldset>
        <legend>Days</legend>
        {dayNames.map((dayName, index) => (
          <label key={dayName} className="inline">
            <input type="checkbox" checked={days.includes(index + 1)} onChange={() => toggleDay(index + 1)} />
            {dayName}
          </label>
        ))}
      </fieldset>

      <label>
        Start date (optional, default today)
        <input type="date" value={startDate} onChange={(e) => setStartDate(e.target.value)} />
      </label>
      <label>
        End date (optional)
        <input type="date" value={endDate} onChange={(e) => setEndDate(e.target.value)} />
      </label>
      <FormError error={error} />
      <button type="submit" className="primary" disabled={busy} aria-busy={busy}>Add medicine</button>
    </form>
  );
}
