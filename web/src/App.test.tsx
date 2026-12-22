import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { App } from "./App";
import { api, clearToken, hasToken, setToken } from "./api";

describe("App", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    clearToken();
    setToken("test-token");
    vi.spyOn(api, "getToday").mockResolvedValue([]);
    vi.spyOn(api, "listPatients").mockResolvedValue([]);
    vi.spyOn(api, "listAlerts").mockResolvedValue([]);
  });

  // WEB-28
  it("opens on the Today screen and has Today, Patients, Alerts and Log out", async () => {
    render(<App />);

    expect(await screen.findByRole("heading", { name: "Today" })).toBeInTheDocument();
    for (const name of ["Today", "Patients", "Alerts", "Log out"]) {
      expect(screen.getByRole("button", { name })).toBeVisible();
    }
  });

  // WEB-29
  it("moves between the screens", async () => {
    render(<App />);
    await screen.findByRole("heading", { name: "Today" });

    await userEvent.click(screen.getByRole("button", { name: "Alerts" }));
    expect(await screen.findByRole("heading", { name: "Alerts" })).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Today" }));
    expect(await screen.findByRole("heading", { name: "Today" })).toBeInTheDocument();
  });

  // WEB-46
  it("marks the open screen in the navigation, and keeps Patients marked on a patient page", async () => {
    render(<App />);
    expect(await screen.findByRole("button", { name: "Today" })).toHaveAttribute("aria-current", "page");
    expect(screen.getByRole("button", { name: "Alerts" })).not.toHaveAttribute("aria-current");

    // Open a patient: the page changes, but "Patients" stays the marked item.
    const patient = { id: "p1", name: "Ammi Test", whatsappNumber: "92XXXXXXXXXX", language: "ur" as const, timeZone: "Asia/Karachi", isActive: true, createdAt: "2030-01-01T00:00:00Z" };
    vi.spyOn(api, "listPatients").mockResolvedValue([patient]);
    vi.spyOn(api, "getPatient").mockResolvedValue(patient);
    vi.spyOn(api, "listMedications").mockResolvedValue([]);
    await userEvent.click(screen.getByRole("button", { name: "Patients" }));
    expect(screen.getByRole("button", { name: "Patients" })).toHaveAttribute("aria-current", "page");
    expect(screen.getByRole("button", { name: "Today" })).not.toHaveAttribute("aria-current");

    await userEvent.click(await screen.findByRole("button", { name: "Ammi Test" }));
    expect(await screen.findByRole("heading", { name: "Ammi Test" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Patients" })).toHaveAttribute("aria-current", "page");
  });

  // WEB-61
  it("has a Prescriptions item between Patients and Alerts that opens the screen", async () => {
    vi.spyOn(api, "listPrescriptions").mockResolvedValue([]);
    render(<App />);

    const nav = await screen.findByRole("navigation", { name: "Main" });
    const labels = within(nav).getAllByRole("button").map((button) => button.textContent);
    expect(labels).toEqual(["Today", "Patients", "Prescriptions", "Alerts", "Log out"]);

    await userEvent.click(screen.getByRole("button", { name: "Prescriptions" }));
    expect(await screen.findByRole("heading", { name: "Prescriptions" })).toBeInTheDocument();
  });

  // WEB-30
  it("Log out forgets the token and shows the login screen", async () => {
    render(<App />);
    await userEvent.click(await screen.findByRole("button", { name: "Log out" }));

    expect(hasToken()).toBe(false);
    expect(await screen.findByRole("button", { name: /log in/i })).toBeInTheDocument();
  });
});
