import { FormEvent, useCallback, useEffect, useRef, useState } from "react";
import { ApiError, api } from "../api";
import { checkPhoto, uploadErrorText } from "../prescriptionRules";
import { formatKarachi } from "../time";
import type { PrescriptionStatus, PrescriptionSummary } from "../types";
import { EmptyState, Loading } from "./Feedback";
import { FormError } from "./FormError";
import { PrescriptionReviewPage } from "./PrescriptionReviewPage";

// The status is always written as text, with a colour and an icon on top.
const statusText: Record<PrescriptionStatus, string> = {
  Draft: "Not read yet",
  Ready: "Ready to review",
  Confirmed: "Confirmed",
  Failed: "Could not be read",
};

/** List of the caregiver's prescriptions, the upload form, and (when one is opened) the review screen. */
export function PrescriptionsPage() {
  const [openId, setOpenId] = useState<string | null>(null);
  const [list, setList] = useState<PrescriptionSummary[] | null>(null);
  const [error, setError] = useState<unknown>(null);
  const latestLoad = useRef(0);

  const load = useCallback(async () => {
    const thisLoad = ++latestLoad.current;
    try {
      const loaded = await api.listPrescriptions();
      if (thisLoad !== latestLoad.current) return;
      setList(loaded);
      setError(null);
    } catch (e) {
      if (thisLoad !== latestLoad.current) return;
      setError(e);
    }
  }, []);

  useEffect(() => {
    if (openId === null) load();
  }, [openId, load]);

  if (openId !== null) return <PrescriptionReviewPage prescriptionId={openId} onBack={() => setOpenId(null)} />;

  return (
    <section>
      <div className="page-head">
        <h2>Prescriptions</h2>
      </div>
      <p className="muted">
        Upload a photo of a prescription. The medicines are read from the photo, but nothing is added to a patient until you check each one and press "Add to patient".
      </p>
      <FormError error={error} />
      {list === null && !error && <Loading what="prescriptions" />}
      {list?.length === 0 && <EmptyState>No prescriptions yet. Upload the first photo below.</EmptyState>}
      <ul className="list">
        {list?.map((prescription) => (
          <li key={prescription.id}>
            <div className="card-head">
              <button className="link card-title" onClick={() => setOpenId(prescription.id)}>
                Prescription of {formatKarachi(prescription.createdAt)}
              </button>
              <span className={`badge badge-${prescription.status.toLowerCase()}`}>{statusText[prescription.status]}</span>
            </div>
          </li>
        ))}
      </ul>
      <UploadForm onUploaded={(id) => setOpenId(id)} />
    </section>
  );
}

function UploadForm({ onUploaded }: { onUploaded: (id: string) => void }) {
  const [file, setFile] = useState<File | null>(null);
  const [fileProblem, setFileProblem] = useState<string | null>(null); // the chosen file is not allowed
  const [uploadProblem, setUploadProblem] = useState<string | null>(null); // the server said no; the same file can be sent again
  const [busy, setBusy] = useState(false);

  function choose(chosen: File | null) {
    setFile(chosen);
    setFileProblem(chosen ? checkPhoto(chosen) : null);
    setUploadProblem(null);
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (!file || fileProblem !== null) return;
    setBusy(true);
    setUploadProblem(null);
    try {
      const created = await api.uploadPrescription(file);
      onUploaded(created.id);
    } catch (e) {
      setUploadProblem(uploadErrorText(e));
    } finally {
      setBusy(false);
    }
  }

  const problem = fileProblem ?? uploadProblem;
  return (
    <form onSubmit={submit}>
      <h3>Upload a prescription photo</h3>
      <label>
        Photo (JPEG or PNG, up to 5 MB)
        <input
          type="file"
          accept="image/jpeg,image/png"
          disabled={busy}
          onChange={(e) => choose(e.target.files?.[0] ?? null)}
        />
      </label>
      {busy && (
        <div className="state" role="status">
          <span className="spinner" aria-hidden="true" />
          Reading the photo, this can take up to 30 seconds...
        </div>
      )}
      <FormError error={problem === null ? null : new ApiError(400, problem)} />
      <button type="submit" className="primary" disabled={busy || file === null || fileProblem !== null} aria-busy={busy}>
        Upload and read
      </button>
    </form>
  );
}
