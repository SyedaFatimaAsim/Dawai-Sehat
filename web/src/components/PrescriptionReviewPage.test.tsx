import { fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api } from "../api";
import type { Medication, MedicineMatch, Patient, PrescriptionDetail, PrescriptionItem } from "../types";
import { PrescriptionReviewPage } from "./PrescriptionReviewPage";

const patient: Patient = {
  id: "p1", name: "Ammi Test", whatsappNumber: "92XXXXXXXXXX", language: "ur",
  timeZone: "Asia/Karachi", isActive: true, createdAt: "2026-12-01T00:00:00Z",
};

const match: MedicineMatch = {
  medicineId: "m1", brandName: "Glucophage", genericName: "Metformin", strength: "500 mg", form: "Tablet", confidence: 0.9,
  lowConfidence: false, strengthMismatch: false, strengthUnverified: false, formMismatch: false,
};

function makeItem(overrides: Partial<PrescriptionItem> = {}): PrescriptionItem {
  return {
    id: "i1", position: 1, name: "Metformin", strength: "500mg", dose: "1+0+1", timesPerDay: 2, duration: "30 days",
    foodInstruction: "after food", status: "Pending", match, ...overrides,
  };
}

function makeDetail(items: PrescriptionItem[], overrides: Partial<PrescriptionDetail> = {}): PrescriptionDetail {
  return {
    id: "rx1", status: "Ready", createdAt: "2026-12-20T07:30:00Z", confirmedAt: null, failureReason: null,
    contentType: "image/jpeg", sizeBytes: 100, items, ...overrides,
  };
}

const user = userEvent.setup();

function careMedicine(name: string, times: string[]): Medication {
  return {
    id: "care-" + name, name, strength: null, doseQuantity: 1, instructions: "any_time", startDate: "2026-12-01", endDate: null,
    createdAt: "2026-12-01T00:00:00Z", schedules: times.map((time) => ({ time, daysOfWeek: [1, 2, 3, 4, 5, 6, 7] })),
  };
}

async function readyToAdd(item = makeItem()) {
  await openWith(makeDetail([item]));
  await choosePatient();
  await tickChecked(card());
}
const addButton = () => within(card()).getByRole("button", { name: /^Add to / });

async function openWith(detail: PrescriptionDetail) {
  vi.mocked(api.getPrescription).mockResolvedValue(detail);
  const onBack = vi.fn();
  render(<PrescriptionReviewPage prescriptionId="rx1" onBack={onBack} />);
  await screen.findByRole("heading", { name: "Prescription" });
  return onBack;
}

const card = (index = 0) => screen.getAllByRole("article")[index];
const choosePatient = () => user.selectOptions(screen.getByLabelText("Patient"), "p1");
const tickChecked = (within_: HTMLElement) => user.click(within(within_).getByLabelText("I checked this medicine against the prescription"));

describe("Prescription review", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    vi.mocked(URL.createObjectURL).mockClear();
    vi.mocked(URL.revokeObjectURL).mockClear();
    vi.spyOn(api, "getPrescription");
    vi.spyOn(api, "getPrescriptionImage").mockResolvedValue(new Blob(["img"]));
    vi.spyOn(api, "listPatients").mockResolvedValue([patient]);
    vi.spyOn(api, "listMedications").mockResolvedValue([]);
    vi.spyOn(api, "createMedication").mockResolvedValue({ id: "med1" });
    vi.spyOn(api, "setPrescriptionItemStatus").mockResolvedValue(makeDetail([]));
    vi.spyOn(api, "confirmPrescription").mockResolvedValue(makeDetail([]));
    vi.spyOn(api, "deletePrescription").mockResolvedValue(undefined);
  });

  // WEB-68
  it("shows a failed prescription with a plain message, the photo and a Delete button, and no medicine cards", async () => {
    await openWith(makeDetail([], { status: "Failed", failureReason: "ReaderTimeout" }));

    expect(screen.getByText(/Reading the photo took too long/)).toBeInTheDocument();
    expect(await screen.findByAltText("The prescription photo")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Delete prescription" })).toBeEnabled();
    expect(screen.queryAllByRole("article")).toHaveLength(0);
  });

  // WEB-69
  it("an unknown failure reason gets the generic message", async () => {
    await openWith(makeDetail([], { status: "Failed", failureReason: "SomethingNew" }));
    expect(screen.getByText(/The photo could not be read\./)).toBeInTheDocument();
  });

  // WEB-70
  it("fetches the photo as a blob, shows it through an object URL and releases the URL afterwards", async () => {
    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem()]));
    const { unmount } = render(<PrescriptionReviewPage prescriptionId="rx1" onBack={vi.fn()} />);

    const image = await screen.findByAltText("The prescription photo");
    expect(image).toHaveAttribute("src", "blob:test-photo");
    expect(api.getPrescriptionImage).toHaveBeenCalledWith("rx1");
    expect(URL.revokeObjectURL).not.toHaveBeenCalled();

    unmount();
    expect(URL.revokeObjectURL).toHaveBeenCalledWith("blob:test-photo");
  });

  // WEB-71
  it("adds nothing by itself: opening a prescription calls neither Care nor the status endpoint", async () => {
    await openWith(makeDetail([makeItem(), makeItem({ id: "i2", position: 2, name: "Panadol" })]));
    await choosePatient();

    expect(api.createMedication).not.toHaveBeenCalled();
    expect(api.setPrescriptionItemStatus).not.toHaveBeenCalled();
  });

  // WEB-72
  it("prefills times and the dose only from an explicit pattern, and says so", async () => {
    await openWith(makeDetail([makeItem({ dose: "1+0+1" })]));

    const item = card();
    expect(within(item).getByText("Suggested from 1+0+1, please check.")).toBeInTheDocument();
    expect(within(item).getByLabelText("Time 1")).toHaveValue("08:00");
    expect(within(item).getByLabelText("Time 2")).toHaveValue("20:00");
    expect(within(item).getByLabelText("Dose quantity (tablets per dose)")).toHaveValue(1);
    expect(within(item).getByLabelText("Medicine name")).toHaveValue("Metformin"); // what was read
    expect(within(item).getByLabelText("Strength (optional)")).toHaveValue("500mg");
    expect(within(item).getByLabelText("Food instruction")).toHaveValue("after_food");
  });

  // WEB-73
  it("a pattern with different amounts fills the times but leaves the dose empty", async () => {
    await openWith(makeDetail([makeItem({ dose: "1+0+2" })]));

    expect(within(card()).getByLabelText("Time 2")).toHaveValue("20:00");
    expect(within(card()).getByLabelText("Dose quantity (tablets per dose)")).toHaveValue(null);
  });

  // WEB-74
  it("without a pattern the times and the dose stay empty, timesPerDay is only a hint, and the food defaults to any time", async () => {
    await openWith(makeDetail([makeItem({ dose: "1 tablet", timesPerDay: 3, foodInstruction: null, duration: null })]));

    const item = card();
    expect(within(item).queryByLabelText("Time 1")).toBeNull();
    expect(within(item).getByLabelText("Dose quantity (tablets per dose)")).toHaveValue(null);
    expect(within(item).getByLabelText("Food instruction")).toHaveValue("any_time");
    expect(within(item).getByText(/says 3 time\(s\) a day/)).toBeInTheDocument();
    expect(within(item).queryByText(/Suggested from/)).toBeNull();
  });

  // WEB-75
  it("shows the duration as read, as a hint only", async () => {
    await openWith(makeDetail([makeItem({ duration: "2 weeks" })]));
    expect(within(card()).getByText(/Duration as read: 2 weeks/)).toBeInTheDocument();
  });

  // WEB-76
  it("Add to patient stays disabled until a patient is chosen AND the check box is ticked", async () => {
    await openWith(makeDetail([makeItem()]));
    const add = within(card()).getByRole("button", { name: /^Add to / });
    expect(screen.getByLabelText("Patient")).toHaveValue(""); // nothing preselected
    expect(add).toBeDisabled();

    await tickChecked(card());
    expect(add).toBeDisabled(); // checked, but no patient

    await user.click(within(card()).getByLabelText("I checked this medicine against the prescription")); // untick
    await choosePatient();
    expect(add).toBeDisabled(); // patient, but not checked

    await tickChecked(card());
    expect(add).toBeEnabled();
  });

  // WEB-77
  it("the catalog suggestion is a separate line and fills name and strength only when Use suggestion is pressed", async () => {
    await openWith(makeDetail([makeItem()]));
    const item = card();

    expect(within(item).getByText("Catalog suggestion: Glucophage (Metformin) 500 mg Tablet")).toBeInTheDocument();
    expect(within(item).getByLabelText("Medicine name")).toHaveValue("Metformin");
    expect(within(item).getByLabelText("Strength (optional)")).toHaveValue("500mg");

    await user.click(within(item).getByRole("button", { name: "Use suggestion" }));

    expect(within(item).getByLabelText("Medicine name")).toHaveValue("Glucophage");
    expect(within(item).getByLabelText("Strength (optional)")).toHaveValue("500 mg");
    expect(within(item).getByLabelText("Food instruction")).toHaveValue("after_food"); // untouched
  });

  // WEB-78
  it("warns in words for every risk flag, and says when there is no catalog match", async () => {
    const risky: MedicineMatch = { ...match, lowConfidence: true, strengthMismatch: true, strengthUnverified: true, formMismatch: true };
    await openWith(makeDetail([makeItem({ match: risky }), makeItem({ id: "i2", position: 2, match: null })]));

    const first = within(card(0));
    expect(first.getByText(/low confidence/i)).toBeInTheDocument();
    expect(first.getByText(/strength on the prescription is different/i)).toBeInTheDocument();
    expect(first.getByText(/strength could not be checked/i)).toBeInTheDocument();
    expect(first.getByText(/form .* is different/i)).toBeInTheDocument();

    const second = within(card(1));
    expect(second.getByText(/No catalog match/)).toBeInTheDocument();
    expect(second.queryByRole("button", { name: "Use suggestion" })).toBeNull();
  });

  // WEB-79
  it("adds the medicine to Care with the checked values, then records Added, then reloads from the server", async () => {
    await openWith(makeDetail([makeItem()]));
    await choosePatient();
    await tickChecked(card());
    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem({ status: "Added" })]));

    await user.click(within(card()).getByRole("button", { name: /^Add to / }));

    expect(api.createMedication).toHaveBeenCalledWith("p1", {
      name: "Metformin", strength: "500mg", doseQuantity: 1, instructions: "after_food", times: ["08:00", "20:00"],
    });
    expect(api.setPrescriptionItemStatus).toHaveBeenCalledWith("rx1", "i1", "Added");
    expect(await within(card()).findByText("This medicine was added to the patient. It cannot be changed here.")).toBeInTheDocument();
    expect(within(card()).queryByRole("button", { name: /^Add to / })).toBeNull(); // locked
  });

  // WEB-80
  it("asks for what is missing instead of guessing: no dose and no times means no call to Care", async () => {
    await openWith(makeDetail([makeItem({ dose: null, timesPerDay: null })]));
    await choosePatient();
    await tickChecked(card());

    await user.click(within(card()).getByRole("button", { name: /^Add to / }));
    expect(await within(card()).findByRole("alert")).toHaveTextContent("Enter how many tablets per dose.");

    await user.type(within(card()).getByLabelText("Dose quantity (tablets per dose)"), "1");
    await user.click(within(card()).getByRole("button", { name: /^Add to / }));
    expect(await within(card()).findByRole("alert")).toHaveTextContent("Add at least one time");
    expect(api.createMedication).not.toHaveBeenCalled();
  });

  // WEB-81
  it("when Care says yes but the status call fails, Retry calls only the status again (never Care twice)", async () => {
    vi.mocked(api.setPrescriptionItemStatus).mockRejectedValueOnce(new ApiError(500, "Request failed (500)."));
    await openWith(makeDetail([makeItem()]));
    await choosePatient();
    await tickChecked(card());

    await user.click(within(card()).getByRole("button", { name: /^Add to / }));

    expect(await within(card()).findByText(/Added to Care, but not recorded here\. Retry\./)).toBeInTheDocument();
    expect(within(card()).queryByRole("button", { name: /^Add to / })).toBeNull();
    expect(api.createMedication).toHaveBeenCalledTimes(1);

    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem({ status: "Added" })]));
    await user.click(within(card()).getByRole("button", { name: "Retry" }));

    expect(api.setPrescriptionItemStatus).toHaveBeenCalledTimes(2);
    expect(api.createMedication).toHaveBeenCalledTimes(1);
    expect(await within(card()).findByText(/was added to the patient/)).toBeInTheDocument();
    expect(within(card()).queryByText(/not recorded here/)).toBeNull();
  });

  // WEB-82
  it("a Care error is shown next to the item and the status is not changed", async () => {
    vi.mocked(api.createMedication).mockRejectedValue(new ApiError(409, "This patient is archived."));
    await openWith(makeDetail([makeItem({ id: "i1" }), makeItem({ id: "i2", position: 2, name: "Panadol" })]));
    await choosePatient();
    await tickChecked(card(0));

    await user.click(within(card(0)).getByRole("button", { name: /^Add to / }));

    expect(await within(card(0)).findByRole("alert")).toHaveTextContent("This patient is archived.");
    expect(within(card(1)).queryByRole("alert")).toBeNull();
    expect(api.setPrescriptionItemStatus).not.toHaveBeenCalled();
    expect(within(card(0)).getByRole("button", { name: /^Add to / })).toBeEnabled(); // can fix and try again
  });

  // WEB-83
  it("shows Care's field errors from a 400 answer", async () => {
    vi.mocked(api.createMedication).mockRejectedValue(new ApiError(400, "x", { times: ["Times must not repeat."] }));
    await openWith(makeDetail([makeItem()]));
    await choosePatient();
    await tickChecked(card());

    await user.click(within(card()).getByRole("button", { name: /^Add to / }));

    expect(await within(card()).findByRole("alert")).toHaveTextContent("times: Times must not repeat.");
  });

  // WEB-84
  it("warns, but does not block, when the patient already has a medicine with the same name", async () => {
    vi.mocked(api.listMedications).mockResolvedValue([
      { id: "x", name: "METFORMIN", strength: null, doseQuantity: 1, instructions: "any_time", startDate: "2026-12-01", endDate: null, createdAt: "2026-12-01T00:00:00Z", schedules: [] },
    ]);
    await openWith(makeDetail([makeItem()]));
    expect(within(card()).queryByText(/already has a medicine/)).toBeNull();

    await choosePatient();
    expect(await within(card()).findByText(/already has a medicine called "Metformin"/)).toBeInTheDocument();
    expect(api.listMedications).toHaveBeenCalledWith("p1");

    await tickChecked(card());
    expect(within(card()).getByRole("button", { name: /^Add to / })).toBeEnabled();
  });

  // WEB-85
  it("Reject and Undo reject change the status on the server and reload", async () => {
    await openWith(makeDetail([makeItem()]));
    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem({ status: "Rejected" })]));

    await user.click(within(card()).getByRole("button", { name: "Reject" }));
    expect(api.setPrescriptionItemStatus).toHaveBeenCalledWith("rx1", "i1", "Rejected");
    expect(await within(card()).findByText(/was rejected/)).toBeInTheDocument();

    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem()]));
    await user.click(within(card()).getByRole("button", { name: "Undo reject" }));
    expect(api.setPrescriptionItemStatus).toHaveBeenLastCalledWith("rx1", "i1", "Pending");
    expect(await within(card()).findByRole("button", { name: "Reject" })).toBeInTheDocument();
  });

  // WEB-86
  it("Confirm prescription is enabled only when no item is Pending", async () => {
    await openWith(makeDetail([makeItem({ status: "Added" }), makeItem({ id: "i2", position: 2, status: "Pending" })]));
    expect(screen.getByRole("button", { name: "Confirm prescription" })).toBeDisabled();

    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem({ status: "Added" }), makeItem({ id: "i2", position: 2, status: "Rejected" })]));
    await user.click(within(card(1)).getByRole("button", { name: "Reject" }));
    const confirm = screen.getByRole("button", { name: "Confirm prescription" });
    await vi.waitFor(() => expect(confirm).toBeEnabled());

    vi.mocked(api.getPrescription).mockResolvedValue(
      makeDetail([makeItem({ status: "Added" }), makeItem({ id: "i2", position: 2, status: "Rejected" })], { status: "Confirmed", confirmedAt: "2026-12-20T08:00:00Z" }),
    );
    await user.click(confirm);
    expect(api.confirmPrescription).toHaveBeenCalledWith("rx1");
    expect(await screen.findByText(/This prescription is confirmed/)).toBeInTheDocument();
  });

  // WEB-87
  it("Confirm is disabled when the prescription has no items", async () => {
    await openWith(makeDetail([]));
    expect(screen.getByRole("button", { name: /^Confirm/ })).toBeDisabled();
  });

  // WEB-88
  it("a Confirmed prescription is read-only: no patient picker, no Add, Reject, Undo or Confirm", async () => {
    await openWith(makeDetail(
      [makeItem({ status: "Added" }), makeItem({ id: "i2", position: 2, status: "Rejected" })],
      { status: "Confirmed", confirmedAt: "2026-12-20T08:00:00Z" },
    ));

    expect(screen.getByText("Confirmed", { selector: ".badge" })).toBeInTheDocument();
    expect(screen.queryByLabelText("Patient")).toBeNull();
    for (const name of ["Add to patient", "Reject", "Undo reject", "Confirm prescription", "Use suggestion"]) {
      expect(screen.queryByRole("button", { name })).toBeNull();
    }
    expect(screen.getByRole("button", { name: "Delete prescription" })).toBeInTheDocument();
  });

  // WEB-89
  it("Delete asks first: Cancel sends nothing, OK deletes and goes back", async () => {
    const confirmDialog = vi.spyOn(window, "confirm").mockReturnValueOnce(false).mockReturnValueOnce(true);
    const onBack = await openWith(makeDetail([makeItem()]));

    await user.click(screen.getByRole("button", { name: "Delete prescription" }));
    expect(api.deletePrescription).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Delete prescription" }));
    expect(confirmDialog).toHaveBeenCalledTimes(2);
    expect(api.deletePrescription).toHaveBeenCalledWith("rx1");
    await vi.waitFor(() => expect(onBack).toHaveBeenCalledOnce());
  });

  // WEB-90
  it("the patient picker offers the caregiver's own active patients only", async () => {
    await openWith(makeDetail([makeItem()]));
    expect(api.listPatients).toHaveBeenCalledWith(); // no includeArchived
    expect(within(screen.getByLabelText("Patient")).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Choose the patient for these medicines", "Ammi Test",
    ]);
  });

  // WEB-91
  it("renders medicine text as plain text, never as HTML", async () => {
    await openWith(makeDetail([makeItem({ name: "<b>Bold</b>", duration: "<i>x</i>" })]));
    expect(within(card()).getAllByText(/<b>Bold<\/b>/).length).toBeGreaterThan(0);
    expect(card().querySelector("b")).toBeNull();
    expect(card().querySelector("i")).toBeNull();
  });

  // WEB-92
  it("blocks the add when Care already has the same name and the same times, and Mark as added calls only the status", async () => {
    vi.mocked(api.listMedications).mockResolvedValue([careMedicine(" METFORMIN ", ["20:00", "08:00"])]);
    await readyToAdd();

    await user.click(addButton());

    expect(await within(card()).findByText(/Care already has this medicine for this patient/)).toBeInTheDocument();
    expect(api.createMedication).not.toHaveBeenCalled();
    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem({ status: "Added" })]));
    await user.click(within(card()).getByRole("button", { name: "Mark as added here (do not add again)" }));
    expect(api.setPrescriptionItemStatus).toHaveBeenCalledWith("rx1", "i1", "Added");
    expect(api.createMedication).not.toHaveBeenCalled();
    expect(await within(card()).findByText(/was added to the patient/)).toBeInTheDocument();
  });

  // WEB-93
  it("the same name with different times is only a warning: the add goes ahead", async () => {
    vi.mocked(api.listMedications).mockResolvedValue([careMedicine("Metformin", ["09:00"])]);
    await readyToAdd();

    expect(await within(card()).findByText(/already has a medicine called/)).toBeInTheDocument();
    await user.click(addButton());

    expect(api.createMedication).toHaveBeenCalledTimes(1);
  });

  // WEB-94
  it("does not add when the fresh medicine list cannot be read", async () => {
    await readyToAdd();
    vi.mocked(api.listMedications).mockRejectedValue(new ApiError(500, "x"));

    await user.click(addButton());

    expect(await within(card()).findByRole("alert")).toHaveTextContent("Could not check the patient's medicines, try again.");
    expect(api.createMedication).not.toHaveBeenCalled();
    expect(addButton()).toBeEnabled();
  });

  // WEB-95
  it.each([0, 500, 503])("after an unclear failure (status %i) the medicine is found in Care: Retry records it, Care is not called again", async (status) => {
    vi.mocked(api.createMedication).mockRejectedValue(new ApiError(status, "unclear"));
    await readyToAdd();
    vi.mocked(api.listMedications).mockResolvedValueOnce([]).mockResolvedValue([careMedicine("Metformin", ["08:00", "20:00"])]);

    await user.click(addButton());

    expect(await within(card()).findByText(/Added to Care, but not recorded here\. Retry\./)).toBeInTheDocument();
    expect(within(card()).queryByRole("button", { name: /^Add to / })).toBeNull();
    vi.mocked(api.getPrescription).mockResolvedValue(makeDetail([makeItem({ status: "Added" })]));
    await user.click(within(card()).getByRole("button", { name: "Retry" }));
    expect(api.setPrescriptionItemStatus).toHaveBeenCalledTimes(1);
    expect(api.createMedication).toHaveBeenCalledTimes(1);
  });

  // WEB-96
  it("after an unclear failure with no medicine in Care the error is shown and the add can be tried again", async () => {
    vi.mocked(api.createMedication).mockRejectedValue(new ApiError(500, "Server broke."));
    await readyToAdd();

    await user.click(addButton());
    expect(await within(card()).findByRole("alert")).toHaveTextContent("Server broke.");
    expect(addButton()).toBeEnabled();

    await user.click(addButton());
    await vi.waitFor(() => expect(api.createMedication).toHaveBeenCalledTimes(2));
  });

  // WEB-97
  it("if the list cannot be read after an unclear failure the item stays locked until Check again can tell", async () => {
    vi.mocked(api.createMedication).mockRejectedValue(new ApiError(0, "Cannot reach the server."));
    await readyToAdd();
    vi.mocked(api.listMedications).mockResolvedValueOnce([]).mockRejectedValue(new ApiError(500, "x"));

    await user.click(addButton());

    expect(await within(card()).findByText(/We could not tell whether it was added/)).toBeInTheDocument();
    expect(within(card()).queryByRole("button", { name: /^Add to / })).toBeNull();

    vi.mocked(api.listMedications).mockResolvedValue([careMedicine("Metformin", ["08:00", "20:00"])]);
    await user.click(within(card()).getByRole("button", { name: "Check again" }));
    expect(await within(card()).findByText(/Added to Care, but not recorded here/)).toBeInTheDocument();
    expect(api.createMedication).toHaveBeenCalledTimes(1);
  });

  // WEB-98
  it("a definite 4xx failure from Care is not treated as unclear: no re-listing, the form stays", async () => {
    vi.mocked(api.createMedication).mockRejectedValue(new ApiError(409, "Archived."));
    await readyToAdd();
    vi.mocked(api.listMedications).mockClear();

    await user.click(addButton());

    expect(await within(card()).findByRole("alert")).toHaveTextContent("Archived.");
    expect(api.listMedications).toHaveBeenCalledTimes(1); // only the check before the add
  });

  // WEB-99
  it("clicking Add twice starts only one add for the item", async () => {
    let finish: (value: { id: string }) => void = () => {};
    vi.mocked(api.createMedication).mockReturnValue(new Promise((resolve) => (finish = resolve)));
    await readyToAdd();

    await user.dblClick(addButton());

    await vi.waitFor(() => expect(api.createMedication).toHaveBeenCalledTimes(1));
    finish({ id: "m" });
    await vi.waitFor(() => expect(api.setPrescriptionItemStatus).toHaveBeenCalledTimes(1));
    expect(api.createMedication).toHaveBeenCalledTimes(1);
  });

  // WEB-100
  it("the check box is cleared when another patient is chosen, and the button names the patient", async () => {
    vi.mocked(api.listPatients).mockResolvedValue([patient, { ...patient, id: "p2", name: "Abbu Test" }]);
    await openWith(makeDetail([makeItem()]));
    await choosePatient();
    await tickChecked(card());
    expect(within(card()).getByRole("button", { name: "Add to Ammi Test" })).toBeEnabled();

    await user.selectOptions(screen.getByLabelText("Patient"), "p2");

    expect(within(card()).getByLabelText("I checked this medicine against the prescription")).not.toBeChecked();
    expect(within(card()).getByRole("button", { name: "Add to Abbu Test" })).toBeDisabled();
  });

  // WEB-101
  it("the patient cannot be changed once a medicine is added or may be in Care", async () => {
    await openWith(makeDetail([makeItem({ status: "Added" }), makeItem({ id: "i2", position: 2, name: "Panadol" })]));
    expect(screen.getByLabelText("Patient")).toBeDisabled();
    expect(screen.getByText(/cannot be changed once a medicine was added/)).toBeInTheDocument();
  });

  // WEB-102
  it("the picker is locked as soon as Care may have a medicine (before the status is recorded)", async () => {
    vi.mocked(api.setPrescriptionItemStatus).mockRejectedValue(new ApiError(500, "x"));
    await readyToAdd();
    await user.click(addButton());
    await within(card()).findByText(/not recorded here/);
    expect(screen.getByLabelText("Patient")).toBeDisabled();
  });

  // WEB-103
  it("refuses a dose Care would not accept before calling Care (0, over 20, not a multiple of 0.25)", async () => {
    await readyToAdd(makeItem({ dose: null, timesPerDay: null }));
    await user.click(within(card()).getByRole("button", { name: "Add time" }));
    fireEvent.change(within(card()).getByLabelText("Time 1"), { target: { value: "08:00" } });
    const dose = within(card()).getByLabelText("Dose quantity (tablets per dose)");

    for (const bad of ["0", "21", "0.3"]) {
      fireEvent.change(dose, { target: { value: bad } });
      await user.click(addButton());
      expect(await within(card()).findByRole("alert")).toHaveTextContent("more than 0 and at most 20");
    }
    expect(api.createMedication).not.toHaveBeenCalled();

    fireEvent.change(dose, { target: { value: "20" } });
    await user.click(addButton());
    await vi.waitFor(() => expect(api.createMedication).toHaveBeenCalledTimes(1));
  });

  // WEB-104
  it("a pattern whose dose Care would refuse leaves the dose empty", async () => {
    await openWith(makeDetail([makeItem({ dose: "25+0+25" })]));
    expect(within(card()).getByLabelText("Time 2")).toHaveValue("20:00");
    expect(within(card()).getByLabelText("Dose quantity (tablets per dose)")).toHaveValue(null);
  });

  // WEB-105
  it("Confirm with nothing added says so and asks first", async () => {
    const dialog = vi.spyOn(window, "confirm").mockReturnValueOnce(false).mockReturnValueOnce(true);
    await openWith(makeDetail([makeItem({ status: "Rejected" })]));
    const button = screen.getByRole("button", { name: "Confirm with nothing added" });

    await user.click(button);
    expect(api.confirmPrescription).not.toHaveBeenCalled();
    await user.click(button);
    expect(dialog).toHaveBeenCalledTimes(2);
    expect(api.confirmPrescription).toHaveBeenCalledWith("rx1");
  });

  // WEB-106
  it("an item status the dashboard does not know is shown as plain text, without a made-up class", async () => {
    await openWith(makeDetail([makeItem({ status: "Mystery" as never })]));
    const badge = within(card()).getByText("Mystery", { selector: ".badge" });
    expect(badge.className).toBe("badge");
    expect(within(card()).queryByRole("button", { name: /^Add to / })).toBeNull();
  });
});
