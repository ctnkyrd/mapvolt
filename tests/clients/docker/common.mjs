// What the tests with Docker images share: a server and a recording proxy that the containers reach by the name
// host.docker.internal, a free-space check before every pull, and helpers to run a container.
//
// The server and the proxy listen on 127.0.0.1 only. Docker Desktop lets a container reach them by that name, and
// nothing outside this machine can. They exist only while a test runs.
import { spawn, spawnSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { startProxy } from "../scripts/proxy.mjs";
import { startServer } from "../scripts/server.mjs";

export const MIN_FREE_GB = 10;

/** Free space in the Docker disk, in GB, as a container sees its root. */
export function dockerFreeGb() {
  const out = spawnSync("docker", ["run", "--rm", "--entrypoint", "df", "alpine:latest", "-k", "/"], { encoding: "utf8" });
  const line = out.stdout.trim().split("\n").pop().split(/\s+/);
  return Number(line[3]) / 1024 / 1024;
}

/** Stops before a pull when less than MIN_FREE_GB is left. */
export function requireFreeSpace() {
  const free = dockerFreeGb();
  if (free < MIN_FREE_GB) throw new Error(`Only ${free.toFixed(1)} GB are free in the Docker disk, ${MIN_FREE_GB} are needed. Not pulling.`);
  return free;
}

export function pull(image) {
  requireFreeSpace();
  const result = spawnSync("docker", ["pull", ...(image.platform ? ["--platform", image.platform] : []), image.ref], { stdio: "inherit" });
  if (result.status !== 0) throw new Error(`docker pull ${image.ref} failed`);
}

/**
 * Runs a container with --rm and a name that starts with mapvolt-. Returns { status, stdout, stderr }.
 * It must not block this process: the server and the proxy live in it.
 */
export function run(name, image, args, { platform, volumes = [], env = {}, entrypoint, network, timeout = 900_000 } = {}) {
  const command = [
    "run", "--rm", "--pull", "never", "--name", `mapvolt-${name}`,
    ...(platform ? ["--platform", platform] : []),
    ...(network ? ["--network", network] : []),
    ...(entrypoint !== undefined ? ["--entrypoint", entrypoint] : []),
    ...volumes.flatMap((v) => ["-v", v]),
    ...Object.entries(env).flatMap(([k, v]) => ["-e", `${k}=${v}`]),
    image, ...args,
  ];
  return new Promise((resolve) => {
    const child = spawn("docker", command, { stdio: ["ignore", "pipe", "pipe"] });
    let stdout = "", stderr = "";
    child.stdout.on("data", (c) => (stdout += c));
    child.stderr.on("data", (c) => (stderr += c));
    const timer = setTimeout(() => {
      // Only our own container, by its name.
      spawnSync("docker", ["stop", `mapvolt-${name}`]);
    }, timeout);
    child.on("exit", (status) => {
      clearTimeout(timer);
      resolve({ status, stdout, stderr });
    });
  });
}

/**
 * A Mapvolt server with documents/clients.yaml (or another document), and a recording proxy in front of it.
 * `base` is the address for a container; `local` the same for this machine.
 */
export async function startRecorded(logFile, options = {}) {
  const server = await startServer(options);
  const proxy = await startProxy({ target: server.url, log: logFile });
  return {
    server,
    proxy,
    local: proxy.url,
    base: `http://host.docker.internal:${proxy.port}`,
    requests: () => (existsSync(logFile) ? readFileSync(logFile, "utf8") : "").split("\n").filter(Boolean).map((line) => JSON.parse(line)),
    stop: async () => {
      await proxy.close();
      await server.stop();
    },
  };
}

/** Writes recorded/<file> from the requests of the proxy log that belong to scenarios. */
export async function writeRecording(file, header, scenarios) {
  const { writeFileSync } = await import("node:fs");
  const { clientsDir } = await import("../scripts/server.mjs");
  const path = await import("node:path");
  const requests = [];
  for (const scenario of scenarios) {
    const seen = new Set();
    for (const r of scenario.requests) {
      if (seen.has(r.query)) continue;
      seen.add(r.query);
      requests.push({
        name: scenario.name,
        settings: scenario.settings,
        method: r.method,
        path: r.path,
        // The address of the proxy is not part of the contract.
        query: r.query.replaceAll(/host\.docker\.internal(:|%3A)\d+/gi, "<server>"),
        headers: Object.fromEntries(["user-agent", "accept"].filter((k) => r.headers[k]).map((k) => [k, r.headers[k]])),
        expect: scenario.expect,
      });
    }
  }
  writeFileSync(path.join(clientsDir, "recorded", file), JSON.stringify({ ...header, source: "recorded", document: "documents/clients.yaml", requests }, null, 2) + "\n");
  return requests.length;
}
