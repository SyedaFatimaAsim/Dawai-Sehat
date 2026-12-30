import { act, render, screen, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api } from "../api";
import type { Adherence } from "../types";
import { AdherenceSection, dayLabel } from "./AdherenceSection";

const dose = (localTime: string, medicines: string, status: Adherence["days"][0]["doses"][0]["status"]) => ({
  scheduledAt: `2026-12-07T${localTime}:00Z`, localTime, medicines, status,
});

const data: Adherence = {
  patientId: "p1",
  timeZone: "Asia/Karachi",
  takenCount: 2,
  missedCount: 1,
  noRecordCount: 3,
  answeredCount: 3,
  adherencePercent: 66,
  days: [
    {
      date: "2026-12-07", taken: 1, missed: 0, noRecord: 0, upcoming: 1, waiting: 0,
      doses: [dose("08:00", "Panadol 500mg", "Taken"), dose("20:00", "Brufen", "Upcoming")],
    },
    {
      date: "2026-12-06", taken: 1, missed: 1, noRecord: 1, upcoming: 0, waiting: 0,
      doses: [dose("08:00", "Panadol 500mg", "Taken"), dose("14:00", "Zinc", "Missed"), dose("20:00", "Vitamin D", "NoRecord")],
    },
    { date: "2026-12-05", taken: 0, missed: 0, noRecord: 0, upcoming: 0, waiting: 0, doses: [] },
  ],
};

describe("AdherenceSection", () => {
  beforeEach(() => vi.restoreAllMocks());

  // WEB-111
  it("shows a loading message, then the days with every status as text", async () => {
    vi.spyOn(api, "getAdherence").mockResolvedValue(data);
    render(<AdherenceSection patientId="p1" />);
    expect(screen.getByRole("status")).toHaveTextContent("Loading the last 7 days");

    expect(await screen.findByText("Today, Mon 7 Dec")).toBeInTheDocument();
    expect(screen.getByText("Sun 6 Dec")).toBeInTheDocument();
    expect(screen.getByText("No doses")).toBeInTheDocument();
    const day = screen.getByText("Sun 6 Dec").closest("li")!;
    expect(within(day).getByText("Taken")).toBeInTheDocument();
    expect(within(day).getByText("Missed")).toBeInTheDocument();
    expect(within(day).getByText("No record")).toBeInTheDocument();
    expect(screen.getByText("Upcoming")).toBeInTheDocument();
    expect(screen.getAllByText("Panadol 500mg")).toHaveLength(2);
    expect(api.getAdherence).toHaveBeenCalledWith("p1", 7);
  });

  // WEB-112
  it("shows the summary line and the percentage", async () => {
    vi.spyOn(api, "getAdherence").mockResolvedValue(data);
    render(<AdherenceSection patientId="p1" />);

    expect(await screen.findByText("Taken: 66% (2 of 3 answered doses)")).toBeInTheDocument();
    expect(screen.getByText("No record: 3 doses")).toBeInTheDocument();
    expect(screen.getByText("No record: 3 doses")).not.toHaveClass("prominent"); // 3 with no record is not more than 3 answered
  });

  // WEB-113
  it("says there are not enough answers instead of a percentage, and shows the No record count next to it", async () => {
    vi.spyOn(api, "getAdherence").mockResolvedValue({
      ...data, takenCount: 1, missedCount: 0, answeredCount: 1, noRecordCount: 6, adherencePercent: null,
    });
    const { container } = render(<AdherenceSection patientId="p1" />);

    expect(await screen.findByText(/Not enough answers to give a percentage \(Taken 1 of 1 answered doses\)/)).toBeInTheDocument();
    expect(container.querySelector(".adherence-summary")).not.toHaveTextContent("%");
    expect(screen.getByText(/No record: 6 doses/)).toHaveClass("prominent"); // 6 with no record is more than 1 answered
  });

  // WEB-114
  it("shows 'No record' with the neutral style, not the missed style", async () => {
    vi.spyOn(api, "getAdherence").mockResolvedValue(data);
    render(<AdherenceSection patientId="p1" />);

    const noRecord = await screen.findByText("No record");
    expect(noRecord).toHaveClass("badge-norecord");
    expect(noRecord).not.toHaveClass("badge-missed");
    expect(screen.getByText("Missed")).toHaveClass("badge-missed");
    expect(screen.getByText(/not counted as missed/)).toBeInTheDocument();
    expect(screen.getByText(/History follows the current medicines, schedule and time zone\./)).toBeInTheDocument();
  });

  // WEB-115
  it("shows an empty message when no doses were scheduled", async () => {
    vi.spyOn(api, "getAdherence").mockResolvedValue({
      ...data, takenCount: 0, missedCount: 0, noRecordCount: 0, answeredCount: 0, adherencePercent: null,
      days: data.days.map((d) => ({ ...d, doses: [] })),
    });
    render(<AdherenceSection patientId="p1" />);

    expect(await screen.findByText("No doses scheduled in the last 7 days.")).toBeInTheDocument();
    expect(screen.queryByText(/answered doses/)).not.toBeInTheDocument();
  });

  // WEB-116
  it("shows an error instead of the loading message when the server fails", async () => {
    vi.spyOn(api, "getAdherence").mockRejectedValue(new ApiError(500, "Request failed (500).", {}));
    render(<AdherenceSection patientId="p1" />);

    expect(await screen.findByText("Request failed (500).")).toBeInTheDocument();
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
  });

  // WEB-117
  it("renders medicine text as plain text, and the date label does not depend on the browser's time zone", async () => {
    const evil = "<img src=x onerror=alert(1)>";
    vi.spyOn(api, "getAdherence").mockResolvedValue({
      ...data, days: [{ ...data.days[0], doses: [dose("08:00", evil, "Taken")] }],
    });
    const { container } = render(<AdherenceSection patientId="p1" />);

    expect(await screen.findByText(evil)).toBeInTheDocument();
    expect(container.querySelector("img")).toBeNull();
    expect(dayLabel("2026-12-01", 3)).toBe("Tue 1 Dec");
  });

  // WEB-118
  it("clears the old patient's doses at once when another patient is opened", async () => {
    const never = new Promise<Adherence>(() => {});
    vi.spyOn(api, "getAdherence").mockImplementation((id) => (id === "p1" ? Promise.resolve(data) : never));
    const { rerender } = render(<AdherenceSection patientId="p1" />);
    expect(await screen.findAllByText("Panadol 500mg")).not.toHaveLength(0);

    rerender(<AdherenceSection patientId="p2" />);

    expect(screen.queryByText("Panadol 500mg")).not.toBeInTheDocument();
    expect(screen.queryByText(/answered doses/)).not.toBeInTheDocument();
    expect(screen.getByRole("status")).toHaveTextContent("Loading the last 7 days");
  });

  // WEB-119
  it("ignores a late answer of the old patient", async () => {
    const other: Adherence = { ...data, patientId: "p2", days: [{ ...data.days[2], doses: [dose("09:00", "Metformin", "Taken")] }] };
    let answerOld: (value: Adherence) => void = () => {};
    const old = new Promise<Adherence>((resolve) => (answerOld = resolve));
    vi.spyOn(api, "getAdherence").mockImplementation((id) => (id === "p1" ? old : Promise.resolve(other)));
    const { rerender } = render(<AdherenceSection patientId="p1" />);
    rerender(<AdherenceSection patientId="p2" />);
    expect(await screen.findByText("Metformin")).toBeInTheDocument();

    await act(async () => answerOld(data)); // the slow answer of patient 1 arrives last

    expect(screen.queryByText("Panadol 500mg")).not.toBeInTheDocument();
    expect(screen.getByText("Metformin")).toBeInTheDocument();
  });

  // WEB-120
  it("reloads once a minute without stacking, and stops when the screen closes", async () => {
    vi.useFakeTimers();
    try {
      const spy = vi.spyOn(api, "getAdherence").mockResolvedValue(data);
      const { unmount } = render(<AdherenceSection patientId="p1" />);
      await act(async () => { await vi.advanceTimersByTimeAsync(0); });
      expect(spy).toHaveBeenCalledTimes(1);

      await act(async () => { await vi.advanceTimersByTimeAsync(59_000); });
      expect(spy).toHaveBeenCalledTimes(1); // not before a minute
      await act(async () => { await vi.advanceTimersByTimeAsync(1_000); });
      expect(spy).toHaveBeenCalledTimes(2);
      await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
      expect(spy).toHaveBeenCalledTimes(3); // one more per minute, never two

      unmount();
      await act(async () => { await vi.advanceTimersByTimeAsync(300_000); });
      expect(spy).toHaveBeenCalledTimes(3);
    } finally {
      vi.useRealTimers();
    }
  });
});
