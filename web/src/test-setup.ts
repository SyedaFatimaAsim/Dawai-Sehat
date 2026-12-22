import "@testing-library/jest-dom/vitest";
import { cleanup } from "@testing-library/react";
import { afterEach, vi } from "vitest";

// jsdom has no object URLs (used to show the prescription photo).
URL.createObjectURL = vi.fn(() => "blob:test-photo");
URL.revokeObjectURL = vi.fn();

afterEach(() => {
  cleanup();
  sessionStorage.clear();
});
