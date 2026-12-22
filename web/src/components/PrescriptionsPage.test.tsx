import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api } from "../api";
import type { PrescriptionDetail } from "../types";
import { PrescriptionsPage } from "./PrescriptionsPage";

const ready: PrescriptionDetail = {
  id: "rx1", status: "Ready", createdAt: "2026-12-20T07:30:00Z", confirmedAt: null, failureReason: null,
  contentType: "image/jpeg", sizeBytes: 100, items: [],
};
const user = userEvent.setup({ applyAccept: false }); // so that the "wrong type" case can really be chosen

const photo = () => new File(["x"], "photo.jpg", { type: "image/jpeg" });

describe("Prescriptions list and upload", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    vi.spyOn(api, "listPrescriptions").mockResolvedValue([]);
    vi.spyOn(api, "getPrescription").mockResolvedValue(ready);
    vi.spyOn(api, "getPrescriptionImage").mockResolvedValue(new Blob(["img"]));
    vi.spyOn(api, "listPatients").mockResolvedValue([]);
  });

  // WEB-62
  it("lists the prescriptions with the date in Pakistan time and the status as text", async () => {
    vi.mocked(api.listPrescriptions).mockResolvedValue([
      { id: "a", status: "Ready", createdAt: "2026-12-20T07:30:00Z", confirmedAt: null },
      { id: "b", status: "Failed", createdAt: "2026-12-19T07:30:00Z", confirmedAt: null },
      { id: "c", status: "Confirmed", createdAt: "2026-12-18T07:30:00Z", confirmedAt: "2026-12-18T08:00:00Z" },
    ]);
    render(<PrescriptionsPage />);

    expect(await screen.findByText(/20 Dec 2026, 12:30 \(PKT\)/)).toBeInTheDocument();
    expect(screen.getByText("Ready to review")).toBeInTheDocument();
    expect(screen.getByText("Could not be read")).toBeInTheDocument();
    expect(screen.getByText("Confirmed")).toBeInTheDocument();
  });

  // WEB-63
  it("uploads the chosen photo and opens it for review", async () => {
    vi.spyOn(api, "uploadPrescription").mockResolvedValue(ready);
    render(<PrescriptionsPage />);
    await screen.findByText(/No prescriptions yet/);

    const file = photo();
    await user.upload(screen.getByLabelText(/Photo \(JPEG or PNG/), file);
    await user.click(screen.getByRole("button", { name: "Upload and read" }));

    expect(api.uploadPrescription).toHaveBeenCalledWith(file);
    expect(await screen.findByRole("heading", { name: "Prescription" })).toBeInTheDocument();
    expect(api.getPrescription).toHaveBeenCalledWith("rx1");
  });

  // WEB-64
  it("shows a clear waiting message while the photo is being read, and the file field only accepts JPEG and PNG", async () => {
    let finish: (value: PrescriptionDetail) => void = () => {};
    vi.spyOn(api, "uploadPrescription").mockReturnValue(new Promise((resolve) => (finish = resolve)));
    render(<PrescriptionsPage />);
    await screen.findByText(/No prescriptions yet/);

    expect(screen.getByLabelText(/Photo \(JPEG or PNG/)).toHaveAttribute("accept", "image/jpeg,image/png");
    await user.upload(screen.getByLabelText(/Photo \(JPEG or PNG/), photo());
    await user.click(screen.getByRole("button", { name: "Upload and read" }));

    expect(await screen.findByRole("status")).toHaveTextContent("Reading the photo, this can take up to 30 seconds");
    expect(screen.getByRole("button", { name: "Upload and read" })).toBeDisabled();

    finish(ready);
    await screen.findByRole("heading", { name: "Prescription" });
  });

  // WEB-65
  it("refuses a wrong type or a photo over 5 MB before anything is sent", async () => {
    vi.spyOn(api, "uploadPrescription");
    render(<PrescriptionsPage />);
    await screen.findByText(/No prescriptions yet/);
    const field = screen.getByLabelText(/Photo \(JPEG or PNG/);

    await user.upload(field, new File(["x"], "notes.txt", { type: "text/plain" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Choose a JPEG or PNG photo.");
    expect(screen.getByRole("button", { name: "Upload and read" })).toBeDisabled();

    await user.upload(field, new File([new Uint8Array(5 * 1024 * 1024 + 1)], "big.jpg", { type: "image/jpeg" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("5 MB");
    expect(screen.getByRole("button", { name: "Upload and read" })).toBeDisabled();
    expect(api.uploadPrescription).not.toHaveBeenCalled();
  });

  // WEB-66
  it.each([
    [429, /upload limit.*tomorrow/],
    [503, /not switched on/],
    [413, /too large/],
    [415, /JPEG or PNG/],
  ])("explains a %i answer to the upload in plain words and stays on the list", async (status, text) => {
    vi.spyOn(api, "uploadPrescription").mockRejectedValue(new ApiError(status, "server text"));
    render(<PrescriptionsPage />);
    await screen.findByText(/No prescriptions yet/);

    await user.upload(screen.getByLabelText(/Photo \(JPEG or PNG/), photo());
    await user.click(screen.getByRole("button", { name: "Upload and read" }));

    expect(await screen.findByRole("alert")).toHaveTextContent(text);
    expect(screen.queryByText("server text")).toBeNull();
    expect(screen.getByRole("heading", { name: "Prescriptions" })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("button", { name: "Upload and read" })).toBeEnabled());
  });

  // WEB-67
  it("does not keep prescription content or the photo in browser storage", async () => {
    vi.spyOn(api, "uploadPrescription").mockResolvedValue(ready);
    render(<PrescriptionsPage />);
    await screen.findByText(/No prescriptions yet/);
    await user.upload(screen.getByLabelText(/Photo \(JPEG or PNG/), photo());
    await user.click(screen.getByRole("button", { name: "Upload and read" }));
    await screen.findByRole("heading", { name: "Prescription" });

    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
  });
});
