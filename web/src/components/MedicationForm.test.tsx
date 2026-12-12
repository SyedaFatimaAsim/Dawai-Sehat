import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api } from "../api";
import { MedicationForm } from "./MedicationForm";

describe("MedicationForm", () => {
  beforeEach(() => vi.restoreAllMocks());

  // WEB-11
  it("sends the medicine with its times and leaves out the defaults", async () => {
    vi.spyOn(api, "createMedication").mockResolvedValue({ id: "m1" });
    const onCreated = vi.fn();
    render(<MedicationForm patientId="p1" onCreated={onCreated} />);

    await userEvent.type(screen.getByLabelText("Medicine name"), "Panadol");
    await userEvent.type(screen.getByLabelText("Strength (optional)"), "500 mg");
    await userEvent.click(screen.getByRole("button", { name: "Add time" }));
    await userEvent.click(screen.getByRole("button", { name: "Add medicine" }));

    expect(api.createMedication).toHaveBeenCalledWith("p1", {
      name: "Panadol",
      strength: "500 mg",
      doseQuantity: 1,
      instructions: "after_food",
      times: ["08:00", "20:00"],
      startDate: undefined,
      endDate: undefined,
      daysOfWeek: undefined, // every day: the server default
    });
    expect(onCreated).toHaveBeenCalledOnce();
  });

  // WEB-12
  it("sends the chosen days when some days are switched off", async () => {
    vi.spyOn(api, "createMedication").mockResolvedValue({ id: "m1" });
    render(<MedicationForm patientId="p1" onCreated={vi.fn()} />);

    await userEvent.type(screen.getByLabelText("Medicine name"), "Panadol");
    await userEvent.click(screen.getByLabelText("Sat"));
    await userEvent.click(screen.getByLabelText("Sun"));
    await userEvent.click(screen.getByRole("button", { name: "Add medicine" }));

    expect(vi.mocked(api.createMedication).mock.calls[0][1].daysOfWeek).toEqual([1, 2, 3, 4, 5]);
  });

  // WEB-13
  it("shows the server validation errors per field and keeps what was typed", async () => {
    vi.spyOn(api, "createMedication").mockRejectedValue(
      new ApiError(400, "One or more validation errors occurred.", { times: ["Times must not repeat."] }),
    );
    const onCreated = vi.fn();
    render(<MedicationForm patientId="p1" onCreated={onCreated} />);

    await userEvent.type(screen.getByLabelText("Medicine name"), "Panadol");
    await userEvent.click(screen.getByRole("button", { name: "Add medicine" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("times: Times must not repeat.");
    expect(screen.getByLabelText("Medicine name")).toHaveValue("Panadol");
    expect(onCreated).not.toHaveBeenCalled();
  });
});
