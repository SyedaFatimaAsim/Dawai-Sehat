import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api } from "../api";
import type { Patient } from "../types";
import { PatientDetailPage } from "./PatientDetailPage";
import { PatientEditForm } from "./PatientEditForm";
import { PatientsPage } from "./PatientsPage";

const active: Patient = {
  id: "p1", name: "Ammi Test", whatsappNumber: "92XXXXXXXXXX", language: "ur",
  timeZone: "Asia/Karachi", isActive: true, createdAt: "2026-12-01T00:00:00Z",
};
const archived: Patient = { ...active, id: "p2", name: "Abbu Test", isActive: false };

describe("patient edit and archive", () => {
  beforeEach(() => vi.restoreAllMocks());

  // WEB-40
  it("edit form sends name, language and time zone, and has no number field", async () => {
    vi.spyOn(api, "updatePatient").mockResolvedValue(active);
    const onSaved = vi.fn();
    render(<PatientEditForm patient={active} onSaved={onSaved} onCancel={vi.fn()} />);

    expect(screen.queryByLabelText(/WhatsApp number/)).toBeNull();
    const name = screen.getByLabelText("Patient name");
    await userEvent.clear(name);
    await userEvent.type(name, "Ammi Jan");
    await userEvent.selectOptions(screen.getByLabelText("Language of the reminders"), "en");
    await userEvent.click(screen.getByRole("button", { name: "Save" }));

    expect(api.updatePatient).toHaveBeenCalledWith("p1", { name: "Ammi Jan", language: "en", timeZone: "Asia/Karachi" });
    expect(onSaved).toHaveBeenCalledOnce();
  });

  // WEB-41
  it("edit form shows the server error and keeps the typed values", async () => {
    vi.spyOn(api, "updatePatient").mockRejectedValue(
      new ApiError(400, "One or more validation errors occurred.", { timeZone: ["Time zone must be an IANA id."] }),
    );
    const onSaved = vi.fn();
    render(<PatientEditForm patient={active} onSaved={onSaved} onCancel={vi.fn()} />);

    await userEvent.click(screen.getByRole("button", { name: "Save" }));

    expect(await screen.findByText(/IANA id/)).toBeTruthy();
    expect(onSaved).not.toHaveBeenCalled();
    expect((screen.getByLabelText("Patient name") as HTMLInputElement).value).toBe("Ammi Test");
  });

  // WEB-42
  it("archive asks first: Cancel sends nothing, OK archives and reloads", async () => {
    vi.spyOn(api, "getPatient").mockResolvedValue(active);
    vi.spyOn(api, "listMedications").mockResolvedValue([]);
    vi.spyOn(api, "archivePatient").mockResolvedValue({ ...active, isActive: false });
    const confirm = vi.spyOn(window, "confirm").mockReturnValueOnce(false).mockReturnValueOnce(true);
    render(<PatientDetailPage patientId="p1" onBack={vi.fn()} />);

    const button = await screen.findByRole("button", { name: "Archive" });
    await userEvent.click(button);
    expect(api.archivePatient).not.toHaveBeenCalled();

    await userEvent.click(button);
    expect(confirm).toHaveBeenCalledTimes(2);
    await waitFor(() => expect(api.archivePatient).toHaveBeenCalledWith("p1"));
    expect(api.getPatient).toHaveBeenCalledTimes(2); // loaded again after the change
  });

  // WEB-43
  it("an archived patient shows the Archived label and Restore, and no medicine form", async () => {
    vi.spyOn(api, "getPatient").mockResolvedValue(archived);
    vi.spyOn(api, "listMedications").mockResolvedValue([]);
    vi.spyOn(api, "restorePatient").mockResolvedValue(active);
    render(<PatientDetailPage patientId="p2" onBack={vi.fn()} />);

    expect(await screen.findByText("Archived")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Add medicine" })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "Restore" }));

    await waitFor(() => expect(api.restorePatient).toHaveBeenCalledWith("p2"));
  });

  // WEB-44
  it("the list hides archived patients until Show archived is ticked, then offers Restore", async () => {
    const list = vi.spyOn(api, "listPatients").mockImplementation(async (includeArchived) =>
      includeArchived ? [active, archived] : [active]);
    vi.spyOn(api, "restorePatient").mockResolvedValue({ ...archived, isActive: true });
    render(<PatientsPage onOpenPatient={vi.fn()} />);

    expect(await screen.findByText("Ammi Test")).toBeTruthy();
    expect(screen.queryByText("Abbu Test")).toBeNull();
    expect(screen.queryByText("Archived")).toBeNull();

    await userEvent.click(screen.getByLabelText("Show archived"));
    expect(await screen.findByText("Abbu Test")).toBeTruthy();
    expect(screen.getByText("Archived")).toBeTruthy();
    expect(list).toHaveBeenLastCalledWith(true);

    await userEvent.click(screen.getByRole("button", { name: "Restore Abbu Test" }));
    await waitFor(() => expect(api.restorePatient).toHaveBeenCalledWith("p2"));
  });

  // WEB-45
  it("a slow answer for an older toggle state never overwrites the newer list", async () => {
    let releaseOld: (value: Patient[]) => void = () => {};
    vi.spyOn(api, "listPatients").mockImplementation((includeArchived) =>
      includeArchived
        ? Promise.resolve([active, archived])
        : new Promise<Patient[]>((resolve) => { releaseOld = resolve; }));
    render(<PatientsPage onOpenPatient={vi.fn()} />);

    await userEvent.click(screen.getByLabelText("Show archived")); // newer request answers first
    expect(await screen.findByText("Abbu Test")).toBeTruthy();
    releaseOld([active]); // the older answer arrives late
    await new Promise((resolve) => setTimeout(resolve, 20));

    expect(screen.getByText("Abbu Test")).toBeTruthy();
  });
});
