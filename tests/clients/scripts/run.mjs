// Runs all client tests: the recorded requests, the browser clients and OWSLib.
//
//   MAPVOLT_TEST_DB="Host=...;Port=...;Username=...;Database=..." node scripts/run.mjs [--only replay|browsers|owslib]
//
// Needs: Node 20 or later, `npm ci` and `npx playwright install chromium` for the browsers, and for OWSLib a Python
// with `pip install -r requirements.txt` (set CLIENTS_PYTHON to its interpreter; default python3).
// The WFS tests of the browsers and of OWSLib also need Docker and the container mapvolt-testdb: they ask PostgreSQL
// what the layers must hold (psql inside the container, see scripts/postgres.mjs).
// The Mapvolt server runs from MAPVOLT_HOST_DLL (a built mapvolt.dll) or, without it, through `dotnet run`.
import { spawn } from "node:child_process";
import path from "node:path";
import { replayAll, report } from "./replay.mjs";
import { clientsDir, startServer } from "./server.mjs";
import { REPLAY_ORIGIN } from "./replay.mjs";

const only = process.argv.includes("--only") ? process.argv[process.argv.indexOf("--only") + 1] : null;
if (!process.env.MAPVOLT_TEST_DB) {
  console.error("Set MAPVOLT_TEST_DB to a connection string of the database that tests/database/seed.sql made.");
  process.exit(2);
}

const run = (command, args, env = {}) =>
  new Promise((resolve) => {
    const child = spawn(command, args, { cwd: clientsDir, stdio: "inherit", env: { ...process.env, ...env } });
    child.on("exit", (code) => resolve(code ?? 1));
  });

const outcome = {};

if (!only || only === "replay") {
  console.log("\n== Layer 1: recorded requests");
  const server = await startServer({ origins: [REPLAY_ORIGIN] });
  try {
    outcome.replay = report(await replayAll(server.url)) === 0;
  } finally {
    await server.stop();
  }
}

if (!only || only === "browsers") {
  console.log("\n== Layer 2: Leaflet, OpenLayers and MapLibre GL JS in headless Chromium");
  outcome.browsers = (await run(path.join(clientsDir, "node_modules", ".bin", "playwright"), ["test"])) === 0;
}

if (!only || only === "owslib") {
  console.log("\n== Layer 2: OWSLib");
  const configured = await startServer({ origins: [] });
  const empty = await startServer({ empty: true });
  const wfs = await startServer({ document: path.join(clientsDir, "documents", "wfs.yaml") }); // pages of 30 features
  try {
    const python = process.env.CLIENTS_PYTHON ?? "python3";
    outcome.owslib =
      (await run(python, ["-I", "-m", "unittest", "discover", "-s", "python", "-v"], {
        MAPVOLT_URL: configured.url,
        MAPVOLT_EMPTY_URL: empty.url,
        MAPVOLT_WFS_URL: wfs.url,
      })) === 0;
  } finally {
    await configured.stop();
    await empty.stop();
    await wfs.stop();
  }
}

console.log("\n== Result");
for (const [name, ok] of Object.entries(outcome)) console.log(`${ok ? "passed" : "FAILED"}  ${name}`);
process.exit(Object.values(outcome).every(Boolean) ? 0 : 1);
