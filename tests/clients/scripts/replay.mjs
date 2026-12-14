// Layer 1: sends the recorded requests of the clients to a Mapvolt server and checks what comes back.
// This is the form of consumer driven contracts that fits here: QGIS and the other clients publish no contract, so
// the contract is what each of them really sends with default settings, kept with its version in recorded/.
//
//   node scripts/replay.mjs [--url <server>]   without --url a server is started and stopped
//
// A file in recorded/ has a "source": "recorded" (a real client ran and was logged) or "from source, not recorded"
// (the request was rebuilt from the client's source code). The report says which.
import { readdirSync, readFileSync } from "node:fs";
import path from "node:path";
import { decodePng } from "./picture.mjs";
import { clientsDir, startServer } from "./server.mjs";

export const REPLAY_ORIGIN = "http://localhost:4173";

/** @returns {Promise<{file: string, client: string, version: string, source: string, name: string, ok: boolean, problems: string[]}[]>} */
export async function replayAll(baseUrl) {
  const folder = path.join(clientsDir, "recorded");
  const results = [];
  for (const file of readdirSync(folder).filter((f) => f.endsWith(".json")).sort()) {
    const recording = JSON.parse(readFileSync(path.join(folder, file), "utf8"));
    for (const request of recording.requests) {
      const problems = await check(baseUrl, request);
      results.push({ file, client: recording.client, version: recording.version, source: recording.source, name: request.name, ok: problems.length === 0, problems });
    }
  }
  return results;
}

async function check(baseUrl, request) {
  const problems = [];
  const headers = {};
  for (const [name, value] of Object.entries(request.headers ?? {})) {
    if (name === "origin") headers.origin = value === "<page origin>" ? REPLAY_ORIGIN : value;
    else if (name === "accept") headers.accept = value;
  }
  const query = request.query.replaceAll("<page origin>", REPLAY_ORIGIN);
  let response;
  try {
    response = await fetch(`${baseUrl}${request.path}?${query}`, { method: request.method, headers, redirect: "manual" });
  } catch (error) {
    return [`no answer: ${error.message}`];
  }
  const expect = request.expect;
  const type = (response.headers.get("content-type") ?? "").split(";")[0];
  const buffer = Buffer.from(await response.arrayBuffer());
  const params = new URLSearchParams(query);
  const get = (name) => [...params].find(([k]) => k.toLowerCase() === name)?.[1];

  if (response.status !== (expect.status ?? 200)) problems.push(`status ${response.status}, expected ${expect.status ?? 200}`);
  if (expect.kind === "png") {
    if (type !== "image/png") problems.push(`content type ${type}, expected image/png: ${buffer.toString("utf8", 0, 300)}`);
    else {
      const picture = decodePng(buffer);
      const width = Number(get("width")), height = Number(get("height"));
      if (picture.width !== width || picture.height !== height) problems.push(`picture ${picture.width} x ${picture.height}, expected ${width} x ${height}`);
    }
  } else if (expect.kind === "error") {
    const text = buffer.toString("utf8");
    if (!/xml/.test(type)) problems.push(`content type ${type}, expected XML`);
    if (!text.includes(`code="${expect.code}"`)) problems.push(`error code ${text.match(/code="([^"]*)"/)?.[1]}, expected ${expect.code}`);
    if (expect.contains && !text.includes(expect.contains)) problems.push(`the text does not contain "${expect.contains}"`);
    if (response.headers.get("cache-control") !== "no-store") problems.push(`Cache-Control is ${response.headers.get("cache-control")}, expected no-store`);
  } else if (expect.kind === "capabilities") {
    const text = buffer.toString("utf8");
    if (!/xml/.test(type)) problems.push(`content type ${type}, expected XML`);
    // The root element depends on the version: WMT_MS_Capabilities for 1.1.1, WMS_Capabilities for 1.3.0.
    const root = { "1.1.1": "WMT_MS_Capabilities", "1.3.0": "WMS_Capabilities" }[expect.version];
    if (!root) problems.push(`unknown version in the expectation: ${expect.version}`);
    else if (!new RegExp(`<${root}[^>]* version="${expect.version}"`).test(text)) problems.push(`no ${root} of version ${expect.version}`);
  } else problems.push(`unknown kind of expectation: ${expect.kind}`);

  // A request with an origin must get it back, because the origin is in server.cors.
  if (headers.origin && response.headers.get("access-control-allow-origin") !== headers.origin) {
    problems.push(`Access-Control-Allow-Origin is ${response.headers.get("access-control-allow-origin")}, expected ${headers.origin}`);
  }
  return problems;
}

export function report(results) {
  let failed = 0;
  for (const r of results) {
    if (!r.ok) failed++;
    console.log(`${r.ok ? "ok  " : "FAIL"} ${r.client} ${r.version} (${r.source}): ${r.name}${r.problems.map((p) => `\n       ${p}`).join("")}`);
  }
  console.log(`${results.length - failed} of ${results.length} recorded requests are answered as expected.`);
  return failed;
}

if (process.argv[1] && path.resolve(process.argv[1]) === new URL(import.meta.url).pathname) {
  const at = process.argv.indexOf("--url");
  const server = at > 0 ? null : await startServer({ origins: [REPLAY_ORIGIN] });
  try {
    const failed = report(await replayAll(at > 0 ? process.argv[at + 1] : server.url));
    process.exitCode = failed ? 1 : 0;
  } finally {
    await server?.stop();
  }
}
