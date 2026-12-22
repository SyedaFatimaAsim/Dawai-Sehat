import { describe, expect, it } from "vitest";
import { ApiError } from "./api";
import {
  MAX_PHOTO_BYTES,
  canConfirm,
  checkPhoto,
  failureText,
  foodToInstructions,
  findSameMedicine,
  hasSameName,
  isValidDose,
  suggestFromPattern,
  uploadErrorText,
} from "./prescriptionRules";
import type { PrescriptionItem } from "./types";

function item(status: PrescriptionItem["status"]): PrescriptionItem {
  return { id: status, position: 1, name: "X", strength: null, dose: null, timesPerDay: null, duration: null, foodInstruction: null, status, match: null };
}

describe("prescription rules", () => {
  // WEB-50
  it("reads times and dose only from an explicit a+b+c pattern", () => {
    expect(suggestFromPattern("1+0+1")).toEqual({ times: ["08:00", "20:00"], doseQuantity: "1" });
    expect(suggestFromPattern("0+0+2")).toEqual({ times: ["20:00"], doseQuantity: "2" });
    expect(suggestFromPattern(" 1 + 1 + 1 ")).toEqual({ times: ["08:00", "14:00", "20:00"], doseQuantity: "1" });
    expect(suggestFromPattern("0.5+0+0.5")).toEqual({ times: ["08:00", "20:00"], doseQuantity: "0.5" });
  });

  // WEB-51
  it("leaves the dose empty when the non-zero parts differ, and suggests nothing for other text", () => {
    expect(suggestFromPattern("1+0+2")).toEqual({ times: ["08:00", "20:00"], doseQuantity: "" });
    for (const text of [null, "", "1 tablet", "twice daily", "1+1", "1+0+1+0", "0+0+0", "a+b+c", "1-0-1"]) {
      expect(suggestFromPattern(text)).toBeNull();
    }
  });

  // WEB-52
  it("checks the photo type and size before it is sent", () => {
    const jpeg = new File(["x"], "a.jpg", { type: "image/jpeg" });
    const png = new File(["x"], "a.png", { type: "image/png" });
    expect(checkPhoto(jpeg)).toBeNull();
    expect(checkPhoto(png)).toBeNull();
    expect(checkPhoto(new File(["x"], "a.txt", { type: "text/plain" }))).toMatch(/JPEG or PNG/);
    expect(checkPhoto(new File([], "a.jpg", { type: "image/jpeg" }))).toMatch(/empty/);
    expect(checkPhoto(new File([new Uint8Array(MAX_PHOTO_BYTES)], "a.jpg", { type: "image/jpeg" }))).toBeNull(); // exactly 5 MB is allowed
    expect(checkPhoto(new File([new Uint8Array(MAX_PHOTO_BYTES + 1)], "a.jpg", { type: "image/jpeg" }))).toMatch(/5 MB/);
  });

  // WEB-53
  it("explains upload errors in plain language", () => {
    expect(uploadErrorText(new ApiError(429, "Daily upload limit reached."))).toMatch(/limit/);
    expect(uploadErrorText(new ApiError(503, "Prescription reading is not configured."))).toMatch(/not switched on/);
    expect(uploadErrorText(new ApiError(413, "x"))).toMatch(/too large/);
    expect(uploadErrorText(new ApiError(415, "x"))).toMatch(/JPEG or PNG/);
    expect(uploadErrorText(new ApiError(0, "Cannot reach the server."))).toBe("Cannot reach the server.");
    expect(uploadErrorText(new ApiError(500, "secret server text"))).toBe("The upload failed. Please try again.");
    expect(uploadErrorText(new Error("x"))).toBe("The upload failed. Please try again.");
  });

  // WEB-54
  it("maps a failure reason to a short text, and an unknown reason to the generic text", () => {
    expect(failureText("ReaderTimeout")).toMatch(/too long/);
    expect(failureText("ReaderRateLimited")).toMatch(/busy/);
    expect(failureText("ReaderInvalidOutput")).toMatch(/clearly/);
    expect(failureText("ReaderUnavailable")).toMatch(/could not be reached/);
    expect(failureText("SomethingNew")).toBe("The photo could not be read.");
    expect(failureText(null)).toBe("The photo could not be read.");
  });

  // WEB-55
  it("confirm is possible only with at least one item and no undecided item", () => {
    expect(canConfirm([])).toBe(false);
    expect(canConfirm([item("Added"), item("Rejected")])).toBe(true);
    expect(canConfirm([item("Added"), item("Pending")])).toBe(false);
    expect(canConfirm([item("Accepted")])).toBe(false);
  });

  // WEB-56
  it("compares medicine names without case, and reads the food instruction", () => {
    expect(hasSameName(["Panadol", "Glucophage"], " panadol ")).toBe(true);
    expect(hasSameName(["Panadol"], "Brufen")).toBe(false);
    expect(hasSameName(["Panadol"], "  ")).toBe(false);
    expect(foodToInstructions("before food")).toBe("before_food");
    expect(foodToInstructions("after food")).toBe("after_food");
    expect(foodToInstructions(null)).toBe("any_time");
  });

  // WEB-107
  it("accepts only doses Care accepts, in steps of 0.25", () => {
    for (const ok of [0.25, 0.5, 1, 2.75, 20]) expect(isValidDose(ok)).toBe(true);
    for (const bad of [0, -1, 0.3, 20.25, 21, Number.NaN]) expect(isValidDose(bad)).toBe(false);
    expect(suggestFromPattern("25+0+25")).toEqual({ times: ["08:00", "20:00"], doseQuantity: "" });
  });

  // WEB-108
  it("finds the same medicine by name (any case) and the same set of times, in any order", () => {
    const med = (name: string, times: string[]) => ({
      id: name, name, strength: null, doseQuantity: 1, instructions: "any_time" as const, startDate: "", endDate: null, createdAt: "",
      schedules: times.map((time) => ({ time, daysOfWeek: [1] })),
    });
    const list = [med("Panadol", ["08:00", "20:00"])];
    expect(findSameMedicine(list, " panadol ", ["20:00", "08:00"])).toBeDefined();
    expect(findSameMedicine(list, "Panadol", ["08:00"])).toBeUndefined();
    expect(findSameMedicine(list, "Brufen", ["08:00", "20:00"])).toBeUndefined();
  });
});
