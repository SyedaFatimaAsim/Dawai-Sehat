import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api } from "../api";
import type { TodayPatient } from "../types";
import { TodayPage } from "./TodayPage";

const today: TodayPatient[] = [
  {
    patientId: "p1",
    patientName: "Test Patient",
    doses: [
      { scheduledAt: "2030-01-01T03:00:00Z", localTime: "08:00", medicines: "Panadol 500mg", status: "Taken" },
      { scheduledAt: "2030-01-01T05:00:00Z", localTime: "10:00", medicines: "Brufen", status: "Missed" },
      { scheduledAt: "2030-01-01T07:00:00Z", localTime: "12:00", medicines: "Aspirin", status: "Waiting" },
      { scheduledAt: "2030-01-01T09:00:00Z", localTime: "14:00", medicines: "Zinc", status: "Upcoming" },
      { scheduledAt: "2030-01-01T01:00:00Z", localTime: "06:00", medicines: "Vitamin D", status: "NoRecord" },
    ],
  },
];

describe("TodayPage", () => {
  beforeEach(() => vi.restoreAllMocks());

  // WEB-20
  it("shows every dose with its time, medicines and the status as text", async () => {
    vi.spyOn(api, "getToday").mockResolvedValue(today);
    render(<TodayPage />);

    expect(await screen.findByText("Test Patient")).toBeInTheDocument();
    const items = screen.getAllByRole("listitem");
    expect(items).toHaveLength(5);
    expect(items[0]).toHaveTextContent("08:00");
    expect(items[0]).toHaveTextContent("Panadol 500mg");
    expect(items[0]).toHaveTextContent("Taken");
    expect(items[1]).toHaveTextContent("Missed");
    expect(items[2]).toHaveTextContent("Waiting");
    expect(items[3]).toHaveTextContent("Upcoming");
    expect(items[4]).toHaveTextContent("No record");
    expect(items[4]).not.toHaveTextContent("Missed");
  });

  // WEB-48
  it("shows a loading message before the first answer, and an error instead of it when the server fails", async () => {
    vi.spyOn(api, "getToday").mockResolvedValue(today);
    const { unmount } = render(<TodayPage />);
    expect(screen.getByRole("status")).toHaveTextContent("Loading today's doses");
    await screen.findByText("Test Patient");
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
    unmount();

    vi.spyOn(api, "getToday").mockRejectedValue(new ApiError(0, "Cannot reach the server."));
    render(<TodayPage />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Cannot reach the server.");
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
  });

  // WEB-21
  it("gives each status its own style, besides the text", async () => {
    vi.spyOn(api, "getToday").mockResolvedValue(today);
    render(<TodayPage />);

    expect(await screen.findByText("Taken")).toHaveClass("badge-taken");
    expect(screen.getByText("Missed")).toHaveClass("badge-missed");
    expect(screen.getByText("Waiting")).toHaveClass("badge-waiting");
    expect(screen.getByText("Upcoming")).toHaveClass("badge-upcoming");
    expect(screen.getByText("No record")).toHaveClass("badge-norecord");
  });

  // WEB-22
  it("says so when there are no patients, and when a patient has no doses today", async () => {
    vi.spyOn(api, "getToday").mockResolvedValueOnce([]);
    const { unmount } = render(<TodayPage />);
    expect(await screen.findByText("No patients yet.")).toBeInTheDocument();
    unmount();

    vi.spyOn(api, "getToday").mockResolvedValue([{ patientId: "p2", patientName: "Quiet Patient", doses: [] }]);
    render(<TodayPage />);
    expect(await screen.findByText("No doses today.")).toBeInTheDocument();
  });

  // WEB-23
  it("shows the error when loading fails", async () => {
    vi.spyOn(api, "getToday").mockRejectedValue(new ApiError(0, "Cannot reach the server."));
    render(<TodayPage />);

    expect(await screen.findByText(/Cannot reach the server/)).toBeInTheDocument();
  });

  // WEB-24
  it("refreshes every 15 seconds", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      vi.spyOn(api, "getToday").mockResolvedValue([]);
      render(<TodayPage />);
      await screen.findByText("No patients yet.");
      expect(api.getToday).toHaveBeenCalledTimes(1);

      await vi.advanceTimersByTimeAsync(15_000);

      expect(api.getToday).toHaveBeenCalledTimes(2);
    } finally {
      vi.useRealTimers();
    }
  });

  // WEB-25
  it("ignores an older answer that arrives after a newer one", async () => {
    let answerOld!: (patients: TodayPatient[]) => void;
    let answerNew!: (patients: TodayPatient[]) => void;
    vi.spyOn(api, "getToday")
      .mockReturnValueOnce(new Promise((resolve) => (answerOld = resolve)))
      .mockReturnValueOnce(new Promise((resolve) => (answerNew = resolve)));
    render(<TodayPage />); // first load: still waiting
    await userEvent.click(screen.getByRole("button", { name: "Refresh now" })); // second load starts

    answerNew([{ ...today[0], patientName: "Newer List" }]);
    expect(await screen.findByText("Newer List")).toBeInTheDocument();
    answerOld([{ ...today[0], patientName: "Older List" }]); // the wrong order
    await Promise.resolve();

    expect(screen.queryByText("Older List")).not.toBeInTheDocument();
    expect(screen.getByText("Newer List")).toBeInTheDocument();
  });

  // WEB-26
  it("does not start the next refresh while the previous load is still running", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      vi.spyOn(api, "getToday").mockReturnValue(new Promise(() => {})); // never answers
      render(<TodayPage />);

      await vi.advanceTimersByTimeAsync(60_000);

      expect(api.getToday).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });
});
