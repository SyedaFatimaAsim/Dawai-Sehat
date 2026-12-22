import { useEffect, useState } from "react";
import { ApiError } from "../api";
import { MAX_DOSE_QUANTITY, foodToInstructions, hasSameName, isValidDose, suggestFromPattern } from "../prescriptionRules";
import type { Instructions, NewMedication, PrescriptionItem } from "../types";
import { FormError } from "./FormError";

interface Props {
  item: PrescriptionItem;
  /** The prescription is Confirmed: nothing can be changed any more. */
  readOnly: boolean;
  patientId: string; // "" = none chosen
  patientName: string;
  /** Names of the medicines the chosen patient already has (for the duplicate warning). */
  existingNames: string[];
  /**
   * What is known about this medicine in Care:
   * added-unrecorded = Care has it, only the status call to Prescription failed (Retry);
   * duplicate = Care already had the same medicine before we added anything (Mark as added);
   * unknown = a failed add left it unclear whether Care has it (Check again).
   */
  careState: CareState | undefined;
  busy: boolean;
  /** An error from the last action on this item (Care or Prescription service), shown next to it. */
  error: unknown;
  onAdd: (medication: NewMedication) => void;
  onRetryStatus: () => void;
  onCheckAgain: () => void;
  onSetStatus: (status: "Rejected" | "Pending") => void;
}

export type CareState = "added-unrecorded" | "duplicate" | "unknown";

const itemStatusText: Record<string, string> = { Pending: "Not decided", Accepted: "Not decided", Added: "Added", Rejected: "Rejected" };
const itemStatusClass: Record<string, string> = {
  Pending: "badge badge-pending",
  Accepted: "badge badge-pending",
  Added: "badge badge-taken",
  Rejected: "badge badge-rejected",
};

/** One medicine that was read from the photo. The form is filled from what was READ, never from the catalog. */
export function PrescriptionItemCard({ item, readOnly, patientId, patientName, existingNames, careState, busy, error, onAdd, onRetryStatus, onCheckAgain, onSetStatus }: Props) {
  const patientChosen = patientId !== "";
  // Only an explicit pattern such as "1+0+1" fills times (and the dose, when all parts are equal).
  const [pattern] = useState(() => suggestFromPattern(item.dose));
  const [name, setName] = useState(item.name);
  const [strength, setStrength] = useState(item.strength ?? "");
  const [doseQuantity, setDoseQuantity] = useState(pattern?.doseQuantity ?? ""); // no default
  const [instructions, setInstructions] = useState<Instructions>(() => foodToInstructions(item.foodInstruction));
  const [times, setTimes] = useState<string[]>(pattern?.times ?? []);
  const [checked, setChecked] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);

  // A tick belongs to one patient: choosing another patient means checking again.
  useEffect(() => setChecked(false), [patientId]);

  const decided = item.status === "Added" || item.status === "Rejected";
  const inCare = careState !== undefined;
  const locked = readOnly || decided || inCare;
  const match = item.match;

  function changeTime(index: number, value: string) {
    setTimes(times.map((time, i) => (i === index ? value : time)));
  }

  function useSuggestion() {
    if (!match) return;
    setName(match.brandName);
    setStrength(match.strength);
  }

  function add() {
    const dose = Number(doseQuantity);
    if (name.trim() === "") return setFormError("Enter the medicine name.");
    if (doseQuantity.trim() === "") return setFormError("Enter how many tablets per dose.");
    if (!isValidDose(dose)) return setFormError(`Tablets per dose must be more than 0 and at most ${MAX_DOSE_QUANTITY}, in steps of 0.25.`);
    if (times.length === 0 || times.some((time) => time === "")) return setFormError("Add at least one time and fill in every time.");
    setFormError(null);
    onAdd({
      name: name.trim(),
      strength: strength.trim() === "" ? undefined : strength.trim(),
      doseQuantity: dose,
      instructions,
      times,
    });
  }

  const titleId = `item-${item.id}`;
  return (
    <article className="item-card" aria-labelledby={titleId}>
      <div className="card-head">
        <h4 id={titleId} className="card-title">{item.position}. {item.name}</h4>
        <span className={itemStatusClass[item.status] ?? "badge"}>{itemStatusText[item.status] ?? item.status}</span>
      </div>

      {/* What was read, for comparison with the form below. */}
      <p className="muted">
        Read from the photo: {item.name}
        {item.strength ? `, ${item.strength}` : ""}
        {item.dose ? `, dose ${item.dose}` : ""}
        {item.duration ? `, duration ${item.duration}` : ""}
      </p>

      <MatchInfo item={item} locked={locked} onUse={useSuggestion} />

      {item.status === "Rejected" ? (
        <>
          <p>This medicine was rejected and will not be added.</p>
          {!readOnly && <button disabled={busy} onClick={() => onSetStatus("Pending")}>Undo reject</button>}
        </>
      ) : item.status === "Added" ? (
        <p>This medicine was added to the patient. It cannot be changed here.</p>
      ) : item.status !== "Pending" && item.status !== "Accepted" ? (
        <p>Status: {item.status}. This medicine cannot be changed here.</p>
      ) : (
        <>
          {pattern && <p className="hint-box">Suggested from {item.dose}, please check.</p>}
          {!pattern && item.timesPerDay !== null && (
            <p className="hint-box">The prescription says {item.timesPerDay} time(s) a day. Set the times yourself.</p>
          )}
          {!pattern && item.dose && <p className="hint-box">Dose as read: {item.dose}. Set the times and the tablets yourself.</p>}
          {item.duration && <p className="hint-box">Duration as read: {item.duration}. Set an end date later on the patient page if needed.</p>}

          <fieldset disabled={locked} className="plain-fieldset">
            <label>
              Medicine name
              <input value={name} onChange={(e) => setName(e.target.value)} />
            </label>
            <label>
              Strength (optional)
              <input value={strength} onChange={(e) => setStrength(e.target.value)} />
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
              Food instruction
              <select value={instructions} onChange={(e) => setInstructions(e.target.value as Instructions)}>
                <option value="before_food">Before food</option>
                <option value="after_food">After food</option>
                <option value="any_time">Any time</option>
              </select>
            </label>
            <fieldset disabled={locked}>
              <legend>Times (patient's local time)</legend>
              {times.length === 0 && <p className="muted">No times yet. Add the times the patient should take it.</p>}
              {times.map((time, index) => (
                <div key={index} className="row">
                  <input type="time" aria-label={`Time ${index + 1}`} value={time} onChange={(e) => changeTime(index, e.target.value)} />
                  <button type="button" onClick={() => setTimes(times.filter((_, i) => i !== index))}>Remove time</button>
                </div>
              ))}
              <button type="button" onClick={() => setTimes([...times, ""])}>Add time</button>
            </fieldset>
          </fieldset>

          {existingNames.length > 0 && hasSameName(existingNames, name) && (
            <p className="warning">Warning: this patient already has a medicine called "{name.trim()}". Check that you are not adding it twice.</p>
          )}

          {careState === "added-unrecorded" && (
            <>
              <p className="warning">Warning: Added to Care, but not recorded here. Retry.</p>
              <button className="primary" disabled={busy} onClick={onRetryStatus}>Retry</button>
            </>
          )}
          {careState === "duplicate" && (
            <>
              <p className="warning">Warning: Care already has this medicine for this patient.</p>
              <button className="primary" disabled={busy} onClick={onRetryStatus}>Mark as added here (do not add again)</button>
            </>
          )}
          {careState === "unknown" && (
            <>
              <p className="warning">Warning: We could not tell whether it was added. Check the patient's medicine list, then press Check again.</p>
              <button className="primary" disabled={busy} onClick={onCheckAgain}>Check again</button>
            </>
          )}
          {!inCare && (
            !readOnly && (
              <>
                <label className="inline">
                  <input type="checkbox" checked={checked} onChange={(e) => setChecked(e.target.checked)} />
                  I checked this medicine against the prescription
                </label>
                <FormError error={formError === null ? null : new ApiError(400, formError)} />
                <div className="actions">
                  <button className="primary" disabled={busy || !patientChosen || !checked} onClick={add}>Add to {patientChosen ? patientName : "patient"}</button>
                  <button disabled={busy} onClick={() => onSetStatus("Rejected")}>Reject</button>
                </div>
                {!patientChosen && <p className="muted">Choose the patient at the top first.</p>}
              </>
            )
          )}
        </>
      )}
      <FormError error={error} />
    </article>
  );
}

/** The catalog suggestion as its own line, with the warnings in words. It changes nothing until "Use suggestion" is pressed. */
function MatchInfo({ item, locked, onUse }: { item: PrescriptionItem; locked: boolean; onUse: () => void }) {
  const match = item.match;
  if (!match) return <p className="warning">Warning: No catalog match. Check this medicine by hand.</p>;

  return (
    <div>
      <p>
        Catalog suggestion: {match.brandName} ({match.genericName}) {match.strength} {match.form}
      </p>
      {match.lowConfidence && <p className="warning">Warning: low confidence. The suggestion may be wrong.</p>}
      {match.strengthMismatch && <p className="warning">Warning: the strength on the prescription is different from the catalog strength.</p>}
      {match.strengthUnverified && <p className="warning">Warning: the strength could not be checked against the catalog.</p>}
      {match.formMismatch && <p className="warning">Warning: the form (tablet, syrup, ...) is different from the catalog.</p>}
      {!locked && <button type="button" onClick={onUse}>Use suggestion</button>}
    </div>
  );
}
