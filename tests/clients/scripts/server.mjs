// Starts a Mapvolt server from the source tree for the client tests, and stops it again.
//
// As a library:   const server = await startServer({ origins: ["http://127.0.0.1:4000"] }); ... await server.stop();
// As a command:   node scripts/server.mjs start [--origin <origin>]... [--document <file>] [--empty]
//                 node scripts/server.mjs stop
//   `start` prints one line with the address, leaves the server running and writes .run/server.json,
//   which `stop` reads.
//
// The server runs from the built output when MAPVOLT_HOST_DLL names it, otherwise through
// `dotnet run --project src/Mapvolt.Host`. MAPVOLT_ARTIFACTS gives `dotnet run` its own --artifacts-path.
// The connection string comes from MAPVOLT_TEST_DB. Nothing is written to the database.
import { spawn } from "node:child_process";
import { closeSync, existsSync, mkdirSync, mkdtempSync, openSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import net from "node:net";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

export const clientsDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const repoDir = path.resolve(clientsDir, "..", "..");
const runDir = path.join(clientsDir, ".run");

export function freePort() {
  return new Promise((resolve, reject) => {
    const probe = net.createServer();
    probe.once("error", reject);
    probe.listen(0, "127.0.0.1", () => {
      const { port } = probe.address();
      probe.close(() => resolve(port));
    });
  });
}

/**
 * @param {object} [options]
 * @param {string[]} [options.origins] Origins for server.cors. Empty: no CORS key at all.
 * @param {string} [options.document] Document template with the line "cors: __CORS__". Default documents/clients.yaml.
 * @param {boolean} [options.empty] Start without a document, from a new data directory: no layers.
 * @param {Record<string,string>} [options.env] Extra environment variables for the server.
 */
export async function startServer(options = {}) {
  const port = await freePort();
  const workDir = mkdtempSync(path.join(tmpdir(), "mapvolt-clients-"));
  const args = [];
  if (!options.empty) {
    const template = readFileSync(options.document ?? path.join(clientsDir, "documents", "clients.yaml"), "utf8");
    const origins = options.origins ?? [];
    const text = origins.length
      ? template.replace("__CORS__", JSON.stringify(origins))
      : template.replace(/^\s*cors: __CORS__\n/m, "");
    const file = path.join(workDir, "mapvolt.yaml");
    writeFileSync(file, text);
    args.push("--config", file);
  } else {
    args.push("--data-dir", path.join(workDir, "data"));
  }
  args.push("--listen", `127.0.0.1:${port}`);

  const dll = process.env.MAPVOLT_HOST_DLL;
  const [command, commandArgs] = dll
    ? ["dotnet", [dll, ...args]]
    : [
        "dotnet",
        [
          "run",
          "--no-launch-profile",
          "--project",
          path.join(repoDir, "src", "Mapvolt.Host"),
          ...(process.env.MAPVOLT_ARTIFACTS ? ["--artifacts-path", process.env.MAPVOLT_ARTIFACTS] : []),
          "--",
          ...args,
        ],
      ];
  const logFile = path.join(workDir, "server.log");
  const logFd = openSync(logFile, "a");
  const readLog = () => (existsSync(logFile) ? readFileSync(logFile, "utf8") : "");
  // Own process group, so that stop() ends `dotnet run` and the server below it, and nothing else.
  const child = spawn(command, commandArgs, {
    detached: true,
    stdio: ["ignore", logFd, logFd],
    env: { ...process.env, ...options.env },
  });
  closeSync(logFd);
  let exited = false;
  child.once("exit", () => (exited = true));

  const url = `http://127.0.0.1:${port}`;
  const stop = async () => {
    if (!exited) {
      try {
        process.kill(-child.pid, "SIGTERM");
      } catch {
        // already gone
      }
      for (let i = 0; i < 100 && !exited; i++) await new Promise((r) => setTimeout(r, 100));
      if (!exited) {
        try {
          process.kill(-child.pid, "SIGKILL");
        } catch {
          // already gone
        }
      }
    }
    rmSync(workDir, { recursive: true, force: true, maxRetries: 2 });
  };

  // /health/ready answers 200 when the revision is loaded. A database that does not answer keeps it at 503.
  const until = Date.now() + 120_000;
  for (;;) {
    if (exited) throw new Error(`The server ended while it started:\n${readLog()}`);
    if (Date.now() > until) {
      const text = readLog();
      await stop();
      throw new Error(`The server was not ready after 120 s:\n${text}`);
    }
    try {
      const response = await fetch(`${url}/health/ready`);
      if (response.status === 200) break;
    } catch {
      // not listening yet
    }
    await new Promise((r) => setTimeout(r, 200));
  }
  return { url, port, pid: child.pid, stop, workDir, log: readLog };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const [command, ...rest] = process.argv.slice(2);
  const stateFile = path.join(runDir, "servers.json"); // every server that `start` made and `stop` has not ended yet
  const known = () => (existsSync(stateFile) ? JSON.parse(readFileSync(stateFile, "utf8")) : []);
  if (command === "start") {
    const origins = [];
    let document;
    let empty = false;
    for (let i = 0; i < rest.length; i++) {
      if (rest[i] === "--origin") origins.push(rest[++i]);
      else if (rest[i] === "--document") document = rest[++i];
      else if (rest[i] === "--empty") empty = true;
      else throw new Error(`Unknown option ${rest[i]}`);
    }
    const server = await startServer({ origins, document, empty });
    mkdirSync(runDir, { recursive: true });
    writeFileSync(stateFile, JSON.stringify([...known(), { url: server.url, pid: server.pid, workDir: server.workDir }]));
    console.log(server.url);
    process.exit(0); // the server keeps running in its own process group
  } else if (command === "stop") {
    const servers = known();
    if (!servers.length) console.log("No server was started by this script.");
    for (const { url, pid, workDir } of servers) {
      try {
        process.kill(-pid, "SIGTERM");
        console.log(`Stopped ${url} (process group ${pid}).`);
      } catch {
        console.log(`${url} was not running.`);
      }
      if (workDir?.startsWith(tmpdir())) rmSync(workDir, { recursive: true, force: true });
    }
    rmSync(stateFile, { force: true });
  } else {
    console.error("Usage: node scripts/server.mjs start [--origin <origin>]... [--document <file>] [--empty] | stop");
    process.exit(2);
  }
}
