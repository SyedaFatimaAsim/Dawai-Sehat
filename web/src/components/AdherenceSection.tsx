import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../api";
import { statusClass, statusText } from "../doseStatus";
import type { Adherence } from "../types";
import { EmptyState, Loading } from "./Feedback";
import { FormError } from "./FormError";

// Slower than the Today screen (15 s): this history changes at most when a dose is answered.
const REFRESH_MILLISECONDS = 60_000;
const DAYS = 7;

const WEEKDAYS = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

// "2026-12-07" is already the patient's local date. It is written out by hand (not with toLocaleDateString), so the
// browser's own time zone and language can never move it to another day or change the words.
export function dayLabel(date: string, index: number): string {
  const [year, month, day] = date.split("-").map(Number);
  const weekday = WEEKDAYS[new Date(Date.UTC(year, month - 1, day)).getUTCDay()];
  const text = `${weekday} ${day} ${MONTHS[month - 1]}`;
  return index === 0 ? `Today, ${text}` : text;
}

/** "Last 7 days" on the patient detail page. A quiet history: it never turns "No record" into "Missed". */
export function AdherenceSection({ patientId }: { patientId: string }) {
  const [data, setData] = useState<Adherence | null>(null);
  const [error, setError] = useState<unknown>(null);

  // Only the newest load may update the screen (same idea as the Today screen).
  const latestLoad = useRef(0);

  const load = useCallback(async () => {
    const thisLoad = ++latestLoad.current;
    try {
      const result = await api.getAdherence(patientId, DAYS);
      if (thisLoad !== latestLoad.current) return;
      setData(result);
      setError(null);
    } catch (e) {
      if (thisLoad !== latestLoad.current) return;
      setError(e);
    }
  }, [patientId]);

  // Load now, then wait a minute AFTER each load has finished. The timer stops when the screen closes.
  // A new patient starts from an empty screen: the old patient's doses must never be visible for another patient.
  useEffect(() => {
    setData(null);
    setError(null);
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

  const hasDoses = data?.days.some((day) => day.doses.length > 0) ?? false;

  return (
    <section aria-label="Last 7 days">
      <h3 className="section-title">Last 7 days</h3>
      <FormError error={error} />
      {data === null && !error && <Loading what="the last 7 days" />}
      {data && !hasDoses && <EmptyState>No doses scheduled in the last 7 days.</EmptyState>}
      {data && hasDoses && (
        <>
          <p className="adherence-summary">
            {data.adherencePercent !== null
              ? `Taken: ${data.adherencePercent}% (${data.takenCount} of ${data.answeredCount} answered doses)`
              : `Not enough answers to give a percentage (Taken ${data.takenCount} of ${data.answeredCount} answered doses).`}
          </p>
          <p className={data.noRecordCount > data.answeredCount ? "adherence-norecord prominent" : "adherence-norecord"}>
            No record: {data.noRecordCount} {data.noRecordCount === 1 ? "dose" : "doses"}
            {data.noRecordCount > data.answeredCount && " (more than the doses with an answer)"}
          </p>
          <p className="muted">
            "No record" is not counted as missed: the app has no answer for that dose. History follows the current medicines,
            schedule and time zone.
          </p>
          <ul className="list">
            {data.days.map((day, index) => (
              <li key={day.date}>
                <div className="adherence-day">{dayLabel(day.date, index)}</div>
                {day.doses.length === 0 ? (
                  <div className="muted">No doses</div>
                ) : (
                  <ul className="dose-strip">
                    {day.doses.map((dose) => (
                      <li key={dose.scheduledAt}>
                        <span className="dose-time-small">{dose.localTime}</span>
                        <span className={statusClass[dose.status]}>{statusText[dose.status]}</span>
                        <span className="dose-medicines">{dose.medicines}</span>
                      </li>
                    ))}
                  </ul>
                )}
              </li>
            ))}
          </ul>
        </>
      )}
    </section>
  );
}
