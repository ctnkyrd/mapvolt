// By hand, before the access step is merged, and again when a document can name clients. Not run in CI.
//
//   MAPVOLT_TEST_DB=... node docker/qgis-keys.mjs [--document <file>]
//
// QGIS keeps a disk cache that survives a restart, and it writes the headers of the request beside each entry. An
// answer to a request with an access key must therefore never be kept: the server sends `Cache-Control: no-store` and
// `Expires: 0` on it. The server here reads a file of keys with one invented key. QGIS (PyQGIS without a screen,
// x86-64 image) draws the layer compass three times: without a login, with the key as the password of a saved Basic
// login, and with the key as a Bearer token of a saved "API header" login. Then its whole home folder is searched for
// the key, for "Bearer <key>" and for the Base64 of "anyname:<key>". Expected: the anonymous map is in the cache, the
// two drawings with a login carried their header and drew without an error, and no file holds the key in any form.
import { createHash, randomBytes } from "node:crypto";
import { copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { pull, run, startRecorded } from "./common.mjs";

// The image of docker/qgis.mjs: QGIS 3.44.16, x86-64 only.
const IMAGE = "qgis/qgis@sha256:fa5380b2abae8e43937d73294f27066f969738aab6c3adf34b7953f67cebecf6";
const PLATFORM = "linux/amd64";
const here = path.dirname(fileURLToPath(import.meta.url));
const document = process.argv.includes("--document") ? process.argv[process.argv.indexOf("--document") + 1] : undefined;

if ((await run("qgis-present", IMAGE, ["true"], { platform: PLATFORM, entrypoint: "" })).status !== 0) pull({ ref: IMAGE, platform: PLATFORM });

const work = mkdtempSync(path.join(tmpdir(), "mapvolt-qgis-keys-"));
const key = "mvk1_" + randomBytes(32).toString("base64url");
const sha256 = createHash("sha256").update(key, "ascii").digest("hex");
const keys = path.join(work, "keys", "keys");
mkdirSync(path.dirname(keys), { mode: 0o700 });
writeFileSync(keys, `{"format":1}\n{"id":"${sha256.slice(0, 12)}","client":"planning","sha256":"${sha256}","created":"2026-12-15"}\n`, { mode: 0o600 });
copyFileSync(path.join(here, "qgis_keys.py"), path.join(work, "qgis_keys.py"));
mkdirSync(path.join(work, "home"));

const recorded = await startRecorded(path.join(work, "requests.jsonl"), { document, env: { MAPVOLT_KEYS: keys } });
const results = [];
const check = (name, ok, detail = "") => {
  results.push(ok);
  console.log(`${ok ? "ok  " : "FAIL"} ${name}${ok ? "" : `: ${detail}`}`);
};
try {
  const direct = await fetch(`${recorded.local}/wms?SERVICE=WMS&REQUEST=GetCapabilities`, { headers: { Authorization: `Bearer ${key}` } });
  check("the server sends no-store and Expires: 0 to a request with the key", /no-store/.test(direct.headers.get("cache-control")) && direct.headers.get("expires") === "0", JSON.stringify([...direct.headers]));

  const container = await run("qgis-keys", IMAGE, ["python3", "/work/qgis_keys.py"], {
    platform: PLATFORM,
    entrypoint: "",
    volumes: [`${work}:/work`],
    env: { MAPVOLT: recorded.base, KEY: key, HOME: "/work/home", QT_QPA_PLATFORM: "offscreen" },
    timeout: 900_000,
  });
  const line = container.stdout.split("\n").find((l) => l.startsWith("RESULT "));
  if (!line) throw new Error(`QGIS gave no result:\n${container.stdout}\n${container.stderr.slice(-3000)}`);
  const result = JSON.parse(line.slice(7));
  console.log(`QGIS ${result.qgis}`);
  for (const login of ["anonymous", "basic", "bearer"]) {
    check(`${login}: the layer is valid and drew without an error`, result[login].valid && result[login].errors.length === 0, JSON.stringify(result[login]));
  }
  const sent = recorded.requests().map((r) => r.headers.authorization ?? "");
  check("QGIS sent the key by Basic", sent.some((a) => a.startsWith("Basic ")));
  check("QGIS sent the key by Bearer", sent.some((a) => a === `Bearer ${key}`));

  const needles = [key, `Bearer ${key}`, Buffer.from(`anyname:${key}`).toString("base64")].map((n) => Buffer.from(n));
  const files = readdirSync(path.join(work, "home"), { recursive: true, withFileTypes: true }).filter((f) => f.isFile());
  const cached = files.filter((f) => f.parentPath.includes(`${path.sep}.cache${path.sep}`));
  const holding = files.filter((f) => needles.some((n) => readFileSync(path.join(f.parentPath, f.name)).includes(n)));
  check("the anonymous map is in the disk cache of QGIS, so the cache works", cached.length > 0, `${files.length} files`);
  check("no file of QGIS holds the key", holding.length === 0, holding.map((f) => path.join(f.parentPath, f.name)).join(", "));
} finally {
  await recorded.stop();
  rmSync(work, { recursive: true, force: true });
}
const failed = results.filter((ok) => !ok).length;
console.log(`${results.length - failed} of ${results.length} checks passed`);
process.exit(failed ? 1 : 0);
