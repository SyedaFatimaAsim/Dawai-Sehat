import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../api";
import type { DoseStatus, TodayPatient } from "../types";
import { EmptyState, Loading } from "./Feedback";
import { FormError } from "./FormError";

const REFRESH_MILLISECONDS = 15_000;

// The status is always written as text, not only shown as a colour (colour alone is hard to see for some people).
const statusClass: Record<DoseStatus, string> = {
  Taken: "badge badge-taken",
  Missed: "badge badge-missed",
  Waiting: "badge badge-waiting",
  Upcoming: "badge badge-upcoming",
  NoRecord: "badge badge-norecord",
};

// The words shown to the caregiver ("NoRecord" is the name in the API).
const statusText: Record<DoseStatus, string> = {
  Taken: "Taken",
  Missed: "Missed",
  Waiting: "Waiting",
  Upcoming: "Upcoming",
  NoRecord: "No record",
};

export function TodayPage() {
  const [patients, setPatients] = useState<TodayPatient[] | null>(null);
  const [error, setError] = useState<unknown>(null);

  // Every load gets a number. Only the newest load may update the screen, so a slow older answer
  // can never overwrite a newer one (same idea as the alerts screen).
  const latestLoad = useRef(0);

  const load = useCallback(async () => {
    const thisLoad = ++latestLoad.current;
    try {
      const result = await api.getToday();
      if (thisLoad !== latestLoad.current) return;
      setPatients(result);
      setError(null);
    } catch (e) {
      if (thisLoad !== latestLoad.current) return;
      setError(e);
    }
  }, []);

  // Load now, then wait 15 seconds AFTER each load has finished (so slow answers never pile up).
  // When the screen closes the timer stops and any load still running is ignored.
  useEffect(() => {
    let stopped = false;
    let timer: ReturnType<typeof setTimeout> | undefined;

    async function tick() {
      await load();
      if (!stopped) timer = setTimeout(tick, REFRESH_MILLISECONDS);
    }
    tick();

    return () => {
      stopped = true;
      clearTimeout(timer);
      latestLoad.current++;
    };
  }, [load]);

  return (
    <section>
      <div className="page-head">
        <h2>Today</h2>
        <button onClick={load}>Refresh now</button>
      </div>
      <p className="muted">"No record" means the app has no answer for a dose whose time is long past. It does not mean the dose was missed: check the Alerts screen.</p>
      <FormError error={error} />
      {patients === null && !error && <Loading what="today's doses" />}
      {patients?.length === 0 && <EmptyState>No patients yet.</EmptyState>}
      {patients?.map((patient) => (
        <div key={patient.patientId} className="today-patient">
          <h3>{patient.patientName}</h3>
          {patient.doses.length === 0 ? (
            <EmptyState>No doses today.</EmptyState>
          ) : (
            <ul className="list">
              {patient.doses.map((dose) => (
                <li key={dose.scheduledAt}>
                  <div className="card-head">
                    <span className="dose-time">{dose.localTime}</span>
                    <span className={statusClass[dose.status]}>{statusText[dose.status]}</span>
                  </div>
                  <div className="dose-medicines">{dose.medicines}</div>
                </li>
              ))}
            </ul>
          )}
        </div>
      ))}
    </section>
  );
}
