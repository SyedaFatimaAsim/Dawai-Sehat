import { defineConfig } from "@playwright/test";
import base from "./playwright.config";

// Same test as `npm run e2e`, but slower (slowMo), with highlights, and recorded as a video.
// Video: web/e2e-output/video/<test folder>/video.webm. Never committed (git-ignored).
export default defineConfig({
  ...base,
  reporter: [["list"]],
  outputDir: "e2e-output/video",
  use: {
    ...base.use,
    video: { mode: "on", size: { width: 1280, height: 800 } },
    launchOptions: { slowMo: 300 },
  },
  metadata: { demo: true },
});
