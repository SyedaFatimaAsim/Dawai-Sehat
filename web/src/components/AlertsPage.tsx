import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "../api";
import { formatKarachi } from "../time";
import type { Alert } from "../types";
import { FormError } from "./FormError";

const REFRESH_MILLISECONDS = 15_000;

const typeText = { Missed: "Missed dose", Unwell: "Patient says they are unwell" };

export function AlertsPage() {
  const [alerts, setAlerts] = useState<Alert[] | null>(null);
  const [unseenOnly, setUnseenOnly] = useState(false);
  const [error, setError] = useState<unknown>(null);

  // Every load gets a number. Only the newest load may update the screen, so a slow older answer
  // (for example from before the filter was changed) can never overwrite a newer list.
  const latestLoad = useRef(0);

  const load = useCallback(async () => {
    const thisLoad = ++latestLoad.current;
    try {
      const result = await api.listAlerts(unseenOnly);
      if (thisLoad !== latestLoad.current) return;
      setAlerts(result);
      setError(null);
    } catch (e) {
      if (thisLoad !== latestLoad.current) return;
      setError(e);
    }
  }, [unseenOnly]);

  // Load now, then wait 15 seconds AFTER each load has finished (so slow answers never pile up).
  // When the screen closes or the filter changes, the timer stops and any load still running is ignored.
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

  async function markSeen(alert: Alert) {
    try {
      await api.markAlertSeen(alert.id);
      await load(); // a newer load: it also makes any older load still running obsolete
    } catch (e) {
      setError(e);
    }
  }

  return (
    <section>
      <h2>Alerts</h2>
      <label className="inline">
        <input type="checkbox" checked={unseenOnly} onChange={(e) => setUnseenOnly(e.target.checked)} />
        Show unseen only
      </label>
      <FormError error={error} />
      {alerts?.length === 0 && <p>No alerts.</p>}
      <ul className="list">
        {alerts?.map((alert) => (
          <li key={alert.id} className={alert.seenAt ? "seen" : "unseen"}>
            <strong>{alert.patientName}</strong> - {typeText[alert.type]}
            {/* An unwell message has no dose, so there is nothing to list: no "not listed" line for it. */}
            {(alert.medicines || alert.type === "Missed") && <div>{alert.medicines ?? "Medicines not listed"}</div>}
            <div className="muted">
              {alert.scheduledAt ? `Dose time: ${formatKarachi(alert.scheduledAt)}` : `Raised: ${formatKarachi(alert.createdAt)}`}
            </div>
            <div className="muted">WhatsApp message to you: {alert.whatsappSent ? "sent" : "not sent"}</div>
            {!alert.seenAt && <button onClick={() => markSeen(alert)}>Mark seen</button>}
          </li>
        ))}
      </ul>
    </section>
  );
}
