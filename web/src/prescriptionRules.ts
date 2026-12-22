// Small pure rules for the Prescriptions screen. No React here, so each rule can be tested on its own.
import { ApiError } from "./api";
import type { Instructions, Medication, PrescriptionItem } from "./types";

// Care accepts a dose quantity above 0 and up to Medication.MaxDoseQuantity (20). The dashboard also asks for steps of 0.25.
export const MAX_DOSE_QUANTITY = 20;

export function isValidDose(value: number): boolean {
  return Number.isFinite(value) && value > 0 && value <= MAX_DOSE_QUANTITY && Number.isInteger(value * 4);
}

export const MAX_PHOTO_BYTES = 5 * 1024 * 1024;

/** Checks the chosen photo before it is sent. Returns a plain-language problem, or null when the file is fine. */
export function checkPhoto(file: File): string | null {
  if (file.type !== "image/jpeg" && file.type !== "image/png") return "Choose a JPEG or PNG photo.";
  if (file.size === 0) return "This file is empty. Choose another photo.";
  if (file.size > MAX_PHOTO_BYTES) return "The photo is bigger than 5 MB. Choose a smaller one.";
  return null;
}

/** Turns an upload error into words a caregiver understands. */
export function uploadErrorText(error: unknown): string {
  if (!(error instanceof ApiError)) return "The upload failed. Please try again.";
  switch (error.status) {
    case 0:
      return error.message; // the "cannot reach the server" text
    case 400:
      return "The photo could not be read as an upload. Choose another photo.";
    case 413:
      return "The photo is too large. The limit is 5 MB.";
    case 415:
      return "Only real JPEG or PNG photos are accepted.";
    case 429:
      return "You have reached today's upload limit. Please try again tomorrow.";
    case 503:
      return "Reading prescriptions is not switched on right now. Please try again later.";
    default:
      return "The upload failed. Please try again.";
  }
}

/** Short friendly text for the failure reason of the Failed status. Unknown reasons get the generic text. */
export function failureText(reason: string | null): string {
  switch (reason) {
    case "ReaderTimeout":
      return "Reading the photo took too long.";
    case "ReaderRateLimited":
      return "The reading service is busy right now.";
    case "ReaderUnavailable":
    case "ReaderNetworkError":
    case "ReaderHttpError":
      return "The reading service could not be reached.";
    case "ReaderInvalidOutput":
    case "ReaderIncomplete":
      return "The photo could not be read clearly.";
    default:
      return "The photo could not be read.";
  }
}

export interface PatternSuggestion {
  times: string[];
  doseQuantity: string; // "" when the parts are not all equal
}

// Fixed times for the three parts of "morning + afternoon + night".
const PATTERN_TIMES = ["08:00", "14:00", "20:00"];

/**
 * Reads an explicit dose pattern such as "1+0+1" (morning + afternoon + night).
 * The times come only from the non-zero parts. The dose quantity is filled only when all non-zero parts are equal.
 * Anything that is not exactly three numbers joined by "+" gives null: nothing is guessed.
 */
export function suggestFromPattern(dose: string | null): PatternSuggestion | null {
  const match = dose?.match(/^\s*(\d+(?:\.\d+)?)\s*\+\s*(\d+(?:\.\d+)?)\s*\+\s*(\d+(?:\.\d+)?)\s*$/);
  if (!match) return null;

  const parts = [match[1], match[2], match[3]].map(Number);
  const times = PATTERN_TIMES.filter((_, i) => parts[i] > 0);
  if (times.length === 0) return null;

  const nonZero = parts.filter((part) => part > 0);
  const allEqual = nonZero.every((part) => part === nonZero[0]);
  // A dose that Care would refuse (too big, not a multiple of 0.25) is not suggested.
  return { times, doseQuantity: allEqual && isValidDose(nonZero[0]) ? String(nonZero[0]) : "" };
}

/** The food instruction as read ("before food" / "after food"), else "any_time". */
export function foodToInstructions(food: string | null): Instructions {
  if (food === "before food") return "before_food";
  if (food === "after food") return "after_food";
  return "any_time";
}

/** A Pending or Accepted item still needs a decision. */
export function isUndecided(item: PrescriptionItem): boolean {
  return item.status === "Pending" || item.status === "Accepted";
}

/** Confirm needs at least one item and a decision (Added or Rejected) for every one of them. */
export function canConfirm(items: PrescriptionItem[]): boolean {
  return items.length > 0 && !items.some(isUndecided);
}

export function hasSameName(existingNames: string[], name: string): boolean {
  const wanted = name.trim().toLowerCase();
  return wanted !== "" && existingNames.some((existing) => existing.trim().toLowerCase() === wanted);
}

function sameSet(a: string[], b: string[]): boolean {
  const left = new Set(a);
  const right = new Set(b);
  return left.size === right.size && [...left].every((value) => right.has(value));
}

/** A medicine of the patient with the same name (trimmed, any case) AND the same set of times. This one must not be added twice. */
export function findSameMedicine(medications: Medication[], name: string, times: string[]): Medication | undefined {
  const wanted = name.trim().toLowerCase();
  return medications.find(
    (medication) =>
      medication.name.trim().toLowerCase() === wanted && sameSet(medication.schedules.map((schedule) => schedule.time), times),
  );
}
