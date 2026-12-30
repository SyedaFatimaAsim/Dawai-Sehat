import { render, screen, within } from "@testing-library/react";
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
  scheduledPastCount: 6,
  adherencePercent: 67,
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

    const summary = await screen.findByText(/Taken 2 of 3 with a recorded answer; 3 with no record/);
    expect(summary).toHaveTextContent("67%");
  });

  // WEB-113
  it("hides the percentage when there is none, and never writes 0%", async () => {
    vi.spyOn(api, "getAdherence").mockResolvedValue({ ...data, takenCount: 0, missedCount: 0, adherencePercent: null });
    render(<AdherenceSection patientId="p1" />);

    const summary = await screen.findByText(/Taken 0 of 0 with a recorded answer/);
    expect(summary).not.toHaveTextContent("%");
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
  });

  // WEB-115
  it("shows an empty message when no doses were scheduled", async () => {
    vi.spyOn(api, "getAdherence").mockResolvedValue({
      ...data, takenCount: 0, missedCount: 0, noRecordCount: 0, scheduledPastCount: 0, adherencePercent: null,
      days: data.days.map((d) => ({ ...d, doses: [] })),
    });
    render(<AdherenceSection patientId="p1" />);

    expect(await screen.findByText("No doses scheduled in the last 7 days.")).toBeInTheDocument();
    expect(screen.queryByText(/with a recorded answer/)).not.toBeInTheDocument();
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
});
