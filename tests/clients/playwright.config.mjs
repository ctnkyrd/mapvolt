import { defineConfig } from "@playwright/test";

// One worker: the tests share one Mapvolt server and one database, and measure pictures pixel by pixel.
export default defineConfig({
  testDir: "tests",
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 120_000,
  reporter: [["list"]],
  use: { browserName: "chromium", viewport: { width: 800, height: 700 }, deviceScaleFactor: 1 },
});
