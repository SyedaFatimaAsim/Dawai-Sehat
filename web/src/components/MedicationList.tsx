import { useState } from "react";
import { api } from "../api";
import type { Medication } from "../types";
import { EmptyState } from "./Feedback";
import { FormError } from "./FormError";

const instructionText = {
  before_food: "before food",
  after_food: "after food",
  any_time: "any time",
};

const dayNames = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

function describeDays(days: number[]): string {
  return days.length === 7 ? "every day" : days.map((day) => dayNames[day - 1]).join(", ");
}

export function MedicationList({
  patientId,
  medications,
  onChanged,
}: {
  patientId: string;
  medications: Medication[];
  onChanged: () => void;
}) {
  const [error, setError] = useState<unknown>(null);

  async function remove(medication: Medication) {
    if (!window.confirm(`Delete ${medication.name}? Reminders for it will stop.`)) return;
    try {
      await api.deleteMedication(patientId, medication.id);
      setError(null);
      onChanged();
    } catch (e) {
      setError(e);
    }
  }

  if (medications.length === 0) return <EmptyState>No medicines yet.</EmptyState>;

  return (
    <>
      <FormError error={error} />
      <ul className="list">
        {medications.map((medication) => (
          <li key={medication.id}>
            <div className="card-title">
              {medication.name}
              {medication.strength && ` ${medication.strength}`}
            </div>
            <div>{medication.doseQuantity} per dose, {instructionText[medication.instructions]}</div>
            <div className="muted">
              {medication.schedules.map((s) => s.time).join(", ")}
              {/* All times of one medicine share the same days (the form sets one set of days), so the first schedule is enough. */}
              {medication.schedules[0] && ` (${describeDays(medication.schedules[0].daysOfWeek)})`}
              {" - from "}{medication.startDate}
              {medication.endDate && ` to ${medication.endDate}`}
            </div>
            <div className="actions">
              <button className="danger" onClick={() => remove(medication)} aria-label={`Delete ${medication.name}`}>Delete</button>
            </div>
          </li>
        ))}
      </ul>
    </>
  );
}
