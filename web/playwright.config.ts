import { defineConfig } from "@playwright/test";

// End-to-end test of the dashboard against a stack that is ALREADY running (see docs/run-locally.md).
// Settings come from environment variables: WEB_URL, REMINDER_URL, TEST_APP_SECRET (see e2e/settings.ts).
// Not part of `npm test` and not run in CI: it needs Docker, Kafka and about 8 minutes.
export default defineConfig({
  testDir: "./e2e",
  testMatch: "*.spec.ts",
  timeout: 15 * 60_000, // the dose timers make the run long
  expect: { timeout: 10_000 },
  workers: 1,
  reporter: [["list"], ["html", { open: "never" }]],
  outputDir: "test-results",
  use: {
    baseURL: process.env.WEB_URL ?? "http://localhost:5173",
    viewport: { width: 1280, height: 800 },
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  projects: [{ name: "chromium", use: { browserName: "chromium" } }],
});
