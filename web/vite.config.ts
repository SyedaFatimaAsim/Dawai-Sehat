import react from "@vitejs/plugin-react";
import { configDefaults, defineConfig } from "vitest/config";

// Dev server on 5173: this is the origin Care allows in appsettings.Development.json (Cors:AllowedOrigins).
export default defineConfig({
  plugins: [react()],
  server: { port: 5173, strictPort: true },
  test: {
    environment: "jsdom",
    globals: true,
    // The Playwright test in e2e/ runs with `npm run e2e` against a running stack, never in `npm test`.
    exclude: [...configDefaults.exclude, "e2e/**"],
    setupFiles: ["./src/test-setup.ts"],
  },
});
