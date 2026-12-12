import react from "@vitejs/plugin-react";
import { defineConfig } from "vitest/config";

// Dev server on 5173: this is the origin Care allows in appsettings.Development.json (Cors:AllowedOrigins).
export default defineConfig({
  plugins: [react()],
  server: { port: 5173, strictPort: true },
  test: {
    environment: "jsdom",
    globals: true,
    setupFiles: ["./src/test-setup.ts"],
  },
});
