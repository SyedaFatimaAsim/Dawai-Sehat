import { useCallback, useEffect, useRef, useState } from "react";
import { ApiError, api } from "../api";
import { canConfirm, failureText, findSameMedicine } from "../prescriptionRules";
import type { Medication, NewMedication, Patient, PrescriptionDetail, PrescriptionItem } from "../types";
import { formatKarachi } from "../time";
import { Loading } from "./Feedback";
import { FormError } from "./FormError";
import { PrescriptionItemCard, type CareState } from "./PrescriptionItemCard";

/**
 * One prescription: the photo, the patient picker and one card per read medicine.
 * Safety: nothing is ever added by itself. The server (Prescription service) stays the source of truth:
 * after every action the detail is loaded again.
 */
export function PrescriptionReviewPage({ prescriptionId, onBack }: { prescriptionId: string; onBack: () => void }) {
  const [detail, setDetail] = useState<PrescriptionDetail | null>(null);
  const [patients, setPatients] = useState<Patient[]>([]);
  const [patientId, setPatientId] = useState("");
  const [existingNames, setExistingNames] = useState<string[]>([]);
  const [namesUnchecked, setNamesUnchecked] = useState(false);
  // What is known about an item in Care (see CareState). It lives here, not in the card, so a reload cannot lose it.
  const [careStates, setCareStates] = useState<Record<string, CareState>>({});
  // The medicine each item was last sent to Care with, for "Check again" after an unclear failure.
  const attempts = useRef<Record<string, NewMedication>>({});
  // Items with an action running: a double click can never start a second add for the same item.
  const inFlight = useRef(new Set<string>());
  const namesRequest = useRef(0);
  const [itemErrors, setItemErrors] = useState<Record<string, unknown>>({});
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);

  const load = useCallback(async () => {
    try {
      setDetail(await api.getPrescription(prescriptionId));
      setError(null);
    } catch (e) {
      setError(e);
    }
  }, [prescriptionId]);

  useEffect(() => {
    load();
  }, [load]);

  useEffect(() => {
    api.listPatients().then(setPatients).catch(setError);
  }, []);

  // One way to read the patient's medicines. Only the newest request may change the screen (a slow old answer is ignored).
  // Returns the list, or null when it could not be read.
  const refreshMedicines = useCallback(async (forPatientId: string): Promise<Medication[] | null> => {
    const thisRequest = ++namesRequest.current;
    try {
      const medications = await api.listMedications(forPatientId);
      if (thisRequest === namesRequest.current) {
        setExistingNames(medications.map((medication) => medication.name));
        setNamesUnchecked(false);
      }
      return medications;
    } catch {
      if (thisRequest === namesRequest.current) {
        setExistingNames([]);
        setNamesUnchecked(true);
      }
      return null;
    }
  }, []);

  useEffect(() => {
    if (patientId === "") {
      namesRequest.current++; // drop a slow answer for the patient that was chosen before
      setExistingNames([]);
      setNamesUnchecked(false);
      return;
    }
    refreshMedicines(patientId);
  }, [patientId, refreshMedicines]);

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setError(null);
    try {
      await action();
    } catch (e) {
      setError(e);
    } finally {
      setBusy(false);
    }
  }

  function setItemError(itemId: string, value: unknown) {
    setItemErrors((previous) => ({ ...previous, [itemId]: value }));
  }

  function setCareState(itemId: string, state: CareState | undefined) {
    setCareStates(({ [itemId]: _old, ...rest }) => (state ? { ...rest, [itemId]: state } : rest));
  }

  /** Tells the Prescription service that the item is in Care. Never calls Care. */
  async function recordAdded(item: PrescriptionItem) {
    try {
      await api.setPrescriptionItemStatus(prescriptionId, item.id, "Added");
    } catch (e) {
      setItemError(item.id, e); // the care state stays: the card offers Retry or "Mark as added"
      return;
    }
    setCareState(item.id, undefined);
    delete attempts.current[item.id];
    await Promise.all([load(), refreshMedicines(patientId)]);
  }

  /** Runs one action for one item, and ignores a second click while it runs. */
  async function guarded(item: PrescriptionItem, action: () => Promise<void>) {
    if (inFlight.current.has(item.id)) return;
    inFlight.current.add(item.id);
    setBusy(true);
    setItemError(item.id, null);
    try {
      await action();
    } finally {
      inFlight.current.delete(item.id);
      setBusy(false);
    }
  }

  // Only a 4xx answer proves that Care did NOT create the medicine. Status 0 (no answer) and 5xx may have happened anyway.
  const isDefiniteFailure = (e: unknown) => e instanceof ApiError && e.status >= 400 && e.status < 500;

  const addItem = (item: PrescriptionItem, medication: NewMedication) =>
    guarded(item, async () => {
      if (patientId === "") return;
      // Care and Prescription cannot share a transaction, so look at Care's list right before adding.
      const fresh = await refreshMedicines(patientId);
      if (fresh === null) return setItemError(item.id, new ApiError(0, "Could not check the patient's medicines, try again."));
      if (findSameMedicine(fresh, medication.name, medication.times)) return setCareState(item.id, "duplicate");

      attempts.current[item.id] = medication;
      try {
        await api.createMedication(patientId, medication);
      } catch (e) {
        if (isDefiniteFailure(e)) return setItemError(item.id, e); // Care said no: nothing was added
        return resolveUnclearAdd(item, medication, e);
      }
      setCareState(item.id, "added-unrecorded");
      await recordAdded(item);
    });

  /** The add failed without a clear answer: look at Care's list to see whether the medicine exists now. */
  async function resolveUnclearAdd(item: PrescriptionItem, medication: NewMedication, original: unknown) {
    const fresh = await refreshMedicines(patientId);
    if (fresh === null) return setCareState(item.id, "unknown"); // locked until Check again works
    if (findSameMedicine(fresh, medication.name, medication.times)) return setCareState(item.id, "added-unrecorded");
    setCareState(item.id, undefined); // it is not there: the caregiver may add again
    setItemError(item.id, original);
  }

  const checkAgain = (item: PrescriptionItem) =>
    guarded(item, async () => {
      const medication = attempts.current[item.id];
      if (!medication) return setCareState(item.id, undefined);
      await resolveUnclearAdd(item, medication, new ApiError(0, "Care does not have this medicine. You can add it again."));
    });

  const retryStatus = (item: PrescriptionItem) => guarded(item, () => recordAdded(item));

  async function setStatus(item: PrescriptionItem, status: "Rejected" | "Pending") {
    setBusy(true);
    setItemError(item.id, null);
    try {
      await api.setPrescriptionItemStatus(prescriptionId, item.id, status);
      await load();
    } catch (e) {
      setItemError(item.id, e);
    } finally {
      setBusy(false);
    }
  }

  const confirm = () => {
    const nothingAdded = !detail?.items.some((item) => item.status === "Added");
    if (nothingAdded && !window.confirm("No medicine was added to a patient. Confirm this prescription anyway? It cannot be changed afterwards.")) return;
    run(async () => {
      await api.confirmPrescription(prescriptionId);
      await load();
    });
  };

  const remove = () => {
    if (!window.confirm("Delete this prescription and its photo? Medicines already added to a patient stay.")) return;
    run(async () => {
      await api.deletePrescription(prescriptionId);
      onBack();
    });
  };

  const confirmed = detail?.status === "Confirmed";
  // Medicines of this prescription belong to one patient: once one is added (or may be in Care), the patient cannot change.
  // To use another patient, open the prescription again.
  const patientLocked = Object.keys(careStates).length > 0 || (detail?.items.some((item) => item.status === "Added") ?? false);
  const chosenPatient = patients.find((patient) => patient.id === patientId);

  return (
    <section>
      <button className="link" onClick={onBack}>&larr; All prescriptions</button>
      <FormError error={error} />
      {detail === null && !error && <Loading what="prescription" />}
      {detail && (
        <>
          <div className="page-head">
            <h2>Prescription</h2>
            <span className={`badge badge-${detail.status.toLowerCase()}`}>{detail.status}</span>
          </div>
          <p className="muted">
            Uploaded {formatKarachi(detail.createdAt)}
            {detail.confirmedAt && ` - confirmed ${formatKarachi(detail.confirmedAt)}`}
          </p>

          <PrescriptionPhoto prescriptionId={detail.id} />

          {detail.status === "Failed" && (
            <p className="notice">{failureText(detail.failureReason)} You can look at the photo above and delete this prescription, then upload a clearer photo.</p>
          )}
          {detail.status === "Draft" && <p className="notice">This prescription has not been read yet.</p>}

          {(detail.status === "Ready" || confirmed) && (
            <>
              {confirmed ? (
                <p className="notice">This prescription is confirmed. It cannot be changed.</p>
              ) : (
                <div className="patient-picker">
                  <label>
                    Patient
                    <select
                      value={patientId}
                      onChange={(e) => setPatientId(e.target.value)}
                      disabled={busy || patientLocked}
                    >
                      <option value="">Choose the patient for these medicines</option>
                      {patients.map((patient) => (
                        <option key={patient.id} value={patient.id}>{patient.name}</option>
                      ))}
                    </select>
                  </label>
                  {patientLocked && <p className="muted">The patient cannot be changed once a medicine was added. Open this prescription again to use another patient.</p>}
                  {namesUnchecked && <p className="warning">Warning: the patient's current medicines could not be loaded, so double entries cannot be checked.</p>}
                </div>
              )}

              {detail.items.length === 0 && <p className="state">Nothing was read from this photo. Delete it and try a clearer photo.</p>}
              {detail.items.map((item) => (
                <PrescriptionItemCard
                  key={item.id}
                  item={item}
                  readOnly={confirmed}
                  patientId={patientId}
                  patientName={chosenPatient?.name ?? ""}
                  existingNames={existingNames}
                  careState={careStates[item.id]}
                  busy={busy}
                  error={itemErrors[item.id] ?? null}
                  onAdd={(medication) => addItem(item, medication)}
                  onRetryStatus={() => retryStatus(item)}
                  onCheckAgain={() => checkAgain(item)}
                  onSetStatus={(status) => setStatus(item, status)}
                />
              ))}
            </>
          )}

          <div className="actions">
            {detail.status === "Ready" && (
              <button className="primary" disabled={busy || !canConfirm(detail.items)} onClick={confirm}>
                {detail.items.some((item) => item.status === "Added") ? "Confirm prescription" : "Confirm with nothing added"}
              </button>
            )}
            <button className="danger" disabled={busy} onClick={remove}>Delete prescription</button>
          </div>
          {detail.status === "Ready" && !canConfirm(detail.items) && detail.items.length > 0 && (
            <p className="muted">Add or reject every medicine to confirm.</p>
          )}
        </>
      )}
    </section>
  );
}

/** The photo is fetched with the token as a blob and shown through an object URL, which is released afterwards. */
function PrescriptionPhoto({ prescriptionId }: { prescriptionId: string }) {
  const [url, setUrl] = useState<string | null>(null);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let current = true;
    let created: string | null = null;
    setUrl(null);
    setFailed(false);
    api.getPrescriptionImage(prescriptionId).then(
      (blob) => {
        if (!current) return;
        created = URL.createObjectURL(blob);
        setUrl(created);
      },
      () => current && setFailed(true),
    );
    return () => {
      current = false;
      if (created) URL.revokeObjectURL(created);
    };
  }, [prescriptionId]);

  if (failed) return <p className="warning">Warning: the photo could not be loaded.</p>;
  if (!url) return <Loading what="photo" />;
  return (
    <figure className="prescription-photo">
      <img src={url} alt="The prescription photo" />
    </figure>
  );
}
