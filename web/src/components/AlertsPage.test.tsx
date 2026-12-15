import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { api } from "../api";
import type { Alert } from "../types";
import { AlertsPage } from "./AlertsPage";

const alert: Alert = {
  id: "a1",
  patientId: "p1",
  patientName: "Test Patient",
  type: "Missed",
  doseId: null,
  scheduledAt: "2030-01-01T04:00:00Z", // 09:00 in Karachi (UTC+5)
  medicines: "Panadol 500 mg",
  createdAt: "2030-01-01T04:30:00Z",
  seenAt: null,
  whatsappSent: false,
};

describe("AlertsPage", () => {
  beforeEach(() => vi.restoreAllMocks());

  // WEB-14
  it("shows name, type, medicines, Karachi time and the WhatsApp status", async () => {
    vi.spyOn(api, "listAlerts").mockResolvedValue([alert]);
    render(<AlertsPage />);

    const item = await screen.findByRole("listitem");
    expect(item).toHaveTextContent("Test Patient");
    expect(item).toHaveTextContent("Missed dose");
    expect(item).toHaveTextContent("Panadol 500 mg");
    expect(item).toHaveTextContent("1 Jan 2030, 09:00 (PKT)");
    expect(item).toHaveTextContent("WhatsApp message to you: not sent");
  });

  // WEB-47
  it("shows Unseen or Seen as text on every alert, and a loading message before the first answer", async () => {
    vi.spyOn(api, "listAlerts").mockResolvedValue([alert, { ...alert, id: "a2", seenAt: "2030-01-01T05:00:00Z" }]);
    render(<AlertsPage />);

    expect(screen.getByRole("status")).toHaveTextContent("Loading alerts");
    const [unseen, seen] = await screen.findAllByRole("listitem");
    expect(unseen).toHaveTextContent("Unseen");
    expect(seen).toHaveTextContent("Seen");
    expect(seen).not.toHaveTextContent("Unseen");
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
  });

  // WEB-31: found by the e2e run. An unwell alert has no medicines; it must not say "Medicines not listed"
  it("does not write 'Medicines not listed' for an unwell alert without a dose", async () => {
    vi.spyOn(api, "listAlerts").mockResolvedValue([{ ...alert, type: "Unwell", scheduledAt: null, medicines: null }]);
    render(<AlertsPage />);

    const item = await screen.findByRole("listitem");
    expect(item).toHaveTextContent("Patient says they are unwell");
    expect(item).not.toHaveTextContent("Medicines not listed");
  });

  // WEB-15
  it("marks an alert as seen and reloads the list", async () => {
    vi.spyOn(api, "listAlerts").mockResolvedValueOnce([alert]).mockResolvedValue([{ ...alert, seenAt: "2030-01-01T05:00:00Z" }]);
    vi.spyOn(api, "markAlertSeen").mockResolvedValue(undefined);
    render(<AlertsPage />);

    await userEvent.click(await screen.findByRole("button", { name: "Mark seen" }));

    expect(api.markAlertSeen).toHaveBeenCalledWith("a1");
    expect(screen.queryByRole("button", { name: "Mark seen" })).not.toBeInTheDocument();
  });

  // WEB-16
  it("asks for unseen alerts only when the filter is switched on", async () => {
    vi.spyOn(api, "listAlerts").mockResolvedValue([]);
    render(<AlertsPage />);
    await screen.findByText("No alerts.");

    await userEvent.click(screen.getByLabelText("Show unseen only"));

    expect(api.listAlerts).toHaveBeenLastCalledWith(true);
  });

  // WEB-49
  it("shows Loading instead of the old list when the filter changes", async () => {
    vi.spyOn(api, "listAlerts").mockResolvedValueOnce([alert]).mockReturnValue(new Promise(() => {}));
    render(<AlertsPage />);
    await screen.findByText("Test Patient");

    await userEvent.click(screen.getByLabelText("Show unseen only"));

    expect(screen.getByRole("status")).toHaveTextContent("Loading alerts");
    expect(screen.queryByText("Test Patient")).not.toBeInTheDocument();
  });

  // WEB-17
  it("refreshes every 15 seconds", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      vi.spyOn(api, "listAlerts").mockResolvedValue([]);
      render(<AlertsPage />);
      await screen.findByText("No alerts.");
      expect(api.listAlerts).toHaveBeenCalledTimes(1);

      await vi.advanceTimersByTimeAsync(15_000);

      expect(api.listAlerts).toHaveBeenCalledTimes(2);
    } finally {
      vi.useRealTimers();
    }
  });

  // WEB-18
  it("ignores an older answer that arrives after a newer one", async () => {
    let answerOld!: (alerts: Alert[]) => void;
    let answerNew!: (alerts: Alert[]) => void;
    vi.spyOn(api, "listAlerts")
      .mockReturnValueOnce(new Promise((resolve) => (answerOld = resolve)))
      .mockReturnValueOnce(new Promise((resolve) => (answerNew = resolve)));
    render(<AlertsPage />); // first load: still waiting
    await userEvent.click(screen.getByLabelText("Show unseen only")); // second load starts

    answerNew([{ ...alert, patientName: "Newer List" }]);
    expect(await screen.findByText("Newer List")).toBeInTheDocument();
    answerOld([{ ...alert, patientName: "Older List" }]); // the wrong order
    await Promise.resolve();

    expect(screen.queryByText("Older List")).not.toBeInTheDocument();
    expect(screen.getByText("Newer List")).toBeInTheDocument();
  });

  // WEB-19
  it("does not start the next refresh while the previous load is still running", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      vi.spyOn(api, "listAlerts").mockReturnValue(new Promise(() => {})); // never answers
      render(<AlertsPage />);

      await vi.advanceTimersByTimeAsync(60_000);

      expect(api.listAlerts).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });
});
