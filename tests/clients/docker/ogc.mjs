// An OGC test suite in TEAM Engine (CITE), run in a container against a Mapvolt server with the seed tables.
//
//   MAPVOLT_TEST_DB=... node docker/ogc.mjs --suite wms13|wms11 --out <folder> [--runs basic,core,queryable]
//
// The container is started and stopped by this script. TEAM Engine reaches the server by host.docker.internal;
// the server and the proxy listen on 127.0.0.1 only. The suites are x86-64 images, so they run emulated on ARM.
// The log of every run is written to the folder, with a list of the failed and skipped tests, the messages of the
// suite, and the answer of Mapvolt to the first request of each failed test. The folder is not part of the
// repository: the results are not published, and Mapvolt claims no certification.
//
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import http from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { freePort } from "../scripts/server.mjs";
import { pull, run, startRecorded } from "./common.mjs";

const SUITES = {
  // Digests of 13 December 2026, x86-64.
  wms13: { image: "ogccite/ets-wms13@sha256:0ac80eb3ff9cf50eaf825a7135cbc5d99f3e4936fdf0a5a347618df2da7ad1ad", id: "wms13", version: "1.3.0" },
  wms11: { image: "ogccite/ets-wms11@sha256:100910f145e75ab9f13927a56a359ca42271854e801724578037c3d4cfb51bbd", id: "wms11", version: "1.1.1" },
};
const arg = (name, fallback = null) => (process.argv.includes(name) ? process.argv[process.argv.indexOf(name) + 1] : fallback);
const suite = SUITES[arg("--suite", "wms13")];
const out = arg("--out");
if (!out) throw new Error("--out <folder> is needed: the results are kept outside the repository.");
mkdirSync(out, { recursive: true });
// Run configurations. wms13: basic (the defaults of the suite), core (basic=false: nothing that needs the CITE data
// set), queryable (GetFeatureInfo as well, without the CITE data set). wms11: basic and queryable (the profiles of the
// suite; queryable is its default) and recommended (the basic profile with the recommended parts).
const CONFIGS = {
  wms13: { basic: "", core: "&basic=false", queryable: "&basic=false&queryable=true" },
  wms11: { basic: "&profile=basic", queryable: "", recommended: "&profile=basic&recommended=true" },
};
const configs = CONFIGS[suite.id];
const runs = arg("--runs", Object.keys(configs).join(",")).split(",");
const PLATFORM = "linux/amd64";
const python = process.env.CLIENTS_PYTHON ?? "python3";
const here = path.dirname(fileURLToPath(import.meta.url));

if ((await run("ogc-present", suite.image, ["true"], { platform: PLATFORM, entrypoint: "" })).status !== 0) pull({ ref: suite.image, platform: PLATFORM });

const get = (url, headers) =>
  new Promise((resolve, reject) => {
    const request = http.get(url, { headers, timeout: 0 }, (response) => {
      const chunks = [];
      response.on("data", (c) => chunks.push(c));
      response.on("end", () => resolve({ status: response.statusCode, body: Buffer.concat(chunks).toString("utf8") }));
    });
    request.on("error", reject);
  });
const auth = { Authorization: "Basic " + Buffer.from("ogctest:ogctest").toString("base64"), Accept: "application/xml" };

const work = mkdtempSync(path.join(tmpdir(), "mapvolt-ogc-"));
const recorded = await startRecorded(path.join(work, "requests.jsonl"));
const port = await freePort();
const name = `mapvolt-ogc-${suite.id}`;
const started = spawnSync("docker", ["run", "-d", "--rm", "--name", name, "--platform", PLATFORM, "-p", `127.0.0.1:${port}:8080`, suite.image], { encoding: "utf8" });
if (started.status !== 0) throw new Error(started.stderr);
let failed = false;
try {
  for (let i = 0; ; i++) {
    const up = await get(`http://127.0.0.1:${port}/teamengine/`, {}).catch(() => null);
    if (up?.status === 200) break;
    if (i > 120) throw new Error("TEAM Engine did not start");
    await new Promise((r) => setTimeout(r, 5000));
  }
  const info = await get(`http://127.0.0.1:${port}/teamengine/rest/suites`, auth);
  writeFileSync(path.join(out, `${suite.id}-suite.xml`), info.body);
  console.log(info.body.match(/<title>(.*?)<\/title><version>(.*?)<\/version>/)?.slice(1).join(" version "));

  for (const key of runs) {
    const caps = `${recorded.base}/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=${suite.version}`;
    const url = `http://127.0.0.1:${port}/teamengine/rest/suites/${suite.id}/run?capabilities-url=${encodeURIComponent(caps)}${configs[key]}`;
    const t0 = Date.now();
    const before = recorded.requests().length;
    const result = await get(url, auth);
    const seconds = Math.round((Date.now() - t0) / 1000);
    const log = path.join(out, `${suite.id}-${key}.xml`);
    writeFileSync(log, result.body);
    const summary = spawnSync(python, ["-I", path.join(here, "ogc_summary.py"), log], { encoding: "utf8", maxBuffer: 256 * 1024 * 1024 });
    if (summary.status !== 0) {
      console.log(`${key}: HTTP ${result.status}, no summary: ${summary.stderr.slice(0, 500)}`);
      failed = true;
      continue;
    }
    const data = JSON.parse(summary.stdout);
    const bad = data.tests.filter((t) => !["1", "0"].includes(t.result));
    // Mapvolt's answer to the first request of each test that failed by itself.
    for (const t of bad) {
      t.answers = [];
      for (const r of t.requests.slice(0, 2)) {
        const answer = await fetch(`${recorded.local}/wms?${r.query}`, { headers: { Host: new URL(recorded.base).host } }).catch(() => null);
        const type = answer?.headers.get("content-type") ?? "";
        t.answers.push({ query: r.query, status: answer?.status, type, text: /xml|text/.test(type) ? (await answer.text()).replace(/<\?xml[^>]*>|<!DOCTYPE[^>]*>/g, "").slice(0, 400) : "(picture)", suite: r.parser });
      }
    }
    writeFileSync(path.join(out, `${suite.id}-${key}.json`), JSON.stringify({ counts: data.counts, tests: bad }, null, 2));
    const leaves = data.tests.filter((t) => t.leaf);
    console.log(`${suite.id} ${key}: ${data.tests.length} tests (${leaves.length} without sub-tests), results ${JSON.stringify(data.counts)}, ${seconds} s; ${recorded.requests().length - before} requests to the server`);
    for (const t of bad) console.log(`  result ${t.result} ${t.name} | ${t.assertion}${t.messages.length ? `\n      ${t.messages.slice(0, 3).join("\n      ")}` : ""}`);
  }
} finally {
  spawnSync("docker", ["stop", name]);
  await recorded.stop();
  rmSync(work, { recursive: true, force: true });
}
process.exit(failed ? 1 : 0);
