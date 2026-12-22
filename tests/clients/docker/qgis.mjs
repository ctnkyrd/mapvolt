// QGIS through PyQGIS in a container (x86-64 image, emulated on ARM), against a Mapvolt server with the seed tables.
//
//   MAPVOLT_TEST_DB=... node docker/qgis.mjs [--record]
//   MAPVOLT_DEMO_DB=... node docker/qgis.mjs --demo <document> --picture <file.png>
//
// The first form adds a WMS layer with the settings that the dialog of QGIS gives by default, draws a map, compares
// known pixels and checks that north is up, and looks at what QGIS says for an unknown layer. With --record the
// requests of QGIS, logged by a proxy, are written to recorded/. The second form draws a picture of three layers of
// another document, for a person to look at.
import { copyFileSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { decodePng, hex, pixel } from "../scripts/picture.mjs";
import { pull, run, startRecorded, writeRecording } from "./common.mjs";

// QGIS 3.44.16 (the "ltr" tag on 13 December 2026), x86-64 only.
const IMAGE = "qgis/qgis@sha256:fa5380b2abae8e43937d73294f27066f969738aab6c3adf34b7953f67cebecf6";
const PLATFORM = "linux/amd64";
const here = path.dirname(fileURLToPath(import.meta.url));
const arg = (name) => (process.argv.includes(name) ? process.argv[process.argv.indexOf(name) + 1] : null);

if ((await run("qgis-present", IMAGE, ["true"], { platform: PLATFORM, entrypoint: "" })).status !== 0) pull({ ref: IMAGE, platform: PLATFORM });

const work = mkdtempSync(path.join(tmpdir(), "mapvolt-qgis-"));
copyFileSync(path.join(here, "qgis_wms.py"), path.join(work, "qgis_wms.py"));
const demo = arg("--demo");
const recorded = await startRecorded(path.join(work, "requests.jsonl"), demo
  ? { document: demo, env: { MAPVOLT_DEMO_DB: process.env.MAPVOLT_DEMO_DB } }
  : {});
const results = [];
const check = (name, ok, detail = "") => {
  results.push({ name, ok });
  console.log(`${ok ? "ok  " : "FAIL"} ${name}${ok ? "" : `: ${detail}`}`);
};
try {
  const before = recorded.requests().length;
  const container = await run("qgis", IMAGE, ["python3", "/work/qgis_wms.py"], {
    platform: PLATFORM,
    entrypoint: "",
    volumes: [`${work}:/work`, `${work}:/out`],
    env: { MAPVOLT: recorded.base, MODE: demo ? "demo" : "test", OUT: "/out", QT_QPA_PLATFORM: "offscreen" },
    timeout: 900_000,
  });
  const line = container.stdout.split("\n").find((l) => l.startsWith("RESULT "));
  if (!line) throw new Error(`QGIS gave no result:\n${container.stdout}\n${container.stderr.slice(-3000)}`);
  const result = JSON.parse(line.slice(7));
  console.log(`QGIS ${result.qgis}`);

  if (demo) {
    check("the three layers of the demo are valid in QGIS", result.valid.every(Boolean), JSON.stringify(result.errors));
    const out = arg("--picture");
    copyFileSync(path.join(work, "istanbul.png"), out);
    console.log(`picture: ${out}`);
  } else {
    check("QGIS loads the layer (valid, EPSG:3857)", result.compass_valid && result.compass_crs === "EPSG:3857", result.compass_error);
    check("QGIS takes the extent of the layer from the Capabilities", /^3600029\.9,4800018\.4 : 3600230\.1,4800251\.6$/.test(result.compass_extent ?? ""), result.compass_extent);
    const p = decodePng(readFileSync(path.join(work, "compass.png")));
    // The north-west square: columns 40..79, rows 16..55. The south-east rectangle: columns 160..219, rows 196..225.
    const at = (x, y) => hex(pixel(p, x, y));
    check("the map has the size 256 x 256", p.width === 256 && p.height === 256);
    check("the north-west square and the south-east rectangle are red (#d02010)", at(60, 36) === "#d02010" && at(190, 211) === "#d02010", `${at(60, 36)} ${at(190, 211)}`);
    check("the place between them is white, and so are the two places that mirror them (north is up)", at(120, 120) === "#ffffff" && at(60, 219) === "#ffffff" && at(190, 36) === "#ffffff", `${at(120, 120)} ${at(60, 219)} ${at(190, 36)}`);
    // QGIS gives a degree the same length on both axes. So in 256 x 256 pixels a row lies cos(39.5456) = 0.7711 times as
    // far from the middle as above: 36 becomes 128 - 92 x 0.7711 = 57, 211 becomes 192, and 219 becomes 198.
    for (const [name, layer] of Object.entries(result.degrees)) {
      const q = decodePng(readFileSync(path.join(work, `${name.replace(":", "")}.png`)));
      const colours = [[60, 57], [190, 192], [120, 120], [60, 198], [190, 57]].map(([x, y]) => hex(pixel(q, x, y)));
      check(`${name}: QGIS draws the two shapes in their place, north up`, layer.valid && colours.join() === "#d02010,#d02010,#ffffff,#ffffff,#ffffff", `${colours} ${JSON.stringify(layer)}`);
    }
    check("QGIS reported no error while it drew", (result.draw_errors ?? []).length === 0, JSON.stringify(result.draw_errors));

    check("an unknown layer makes an invalid layer in QGIS, which checks the names itself", result.wrong_valid === false, JSON.stringify(result));
    console.log(`unknown layer: layer error text = ${JSON.stringify(result.wrong_error)} (our text in it: ${/not a layer of this service/.test(result.wrong_error)})`);
    for (const [key, text] of [["jpeg", "FORMAT image/jpeg (not offered)"], ["style", "STYLES nosuchstyle"]]) {
      const e = result.server_errors[key];
      console.log(`${text}: ${JSON.stringify(e)}`);
      const shown = [...(e.draw_errors ?? []), e.provider_error, e.layer_error, ...(e.log ?? []).map((m) => m.message)].join("\n");
      // The text reaches the message log of QGIS, the "Log Messages" panel, because the status is 200.
      const expected = key === "jpeg" ? /Use FORMAT=image\/png/ : /Use a style listed for this layer by GetCapabilities/;
      check(`${text}: our text reaches the message log of QGIS`, expected.test((e.log ?? []).map((m) => m.message).join("\n")), shown);
    }
  }

  if (process.argv.includes("--record") && !demo) {
    const all = recorded.requests();
    const caps = all.filter((r) => /GetCapabilities/i.test(r.query));
    const maps = all.filter((r) => /GetMap/i.test(r.query));
    const good = maps.filter((r) => /layers=compass/i.test(r.query) && !/format=image%2Fjpeg|styles=nosuchstyle/i.test(r.query));
    const jpeg = maps.filter((r) => /format=image%2Fjpeg/i.test(r.query));
    const style = maps.filter((r) => /styles=nosuchstyle/i.test(r.query));
    const count = await writeRecording(`qgis-${result.qgis.replace(/-.*/, "")}.json`, {
      client: "QGIS",
      version: `${result.qgis} (image pinned by digest in docker/qgis.mjs)`,
      how: "QGIS ran without a screen through PyQGIS, in an x86-64 container; the layer was added with the source that the Add WMS layer dialog writes by default. A proxy between it and the server logged every request. The query is kept as QGIS sent it.",
    }, [
      { name: "GetCapabilities when a layer is added", settings: "dialog defaults: dpiMode 7, format image/png, first style", requests: caps, expect: { kind: "capabilities", version: "1.3.0" } },
      { name: "GetMap of the layer compass", settings: "dialog defaults, 256 x 256 pixels at 96 dpi, EPSG:3857", requests: good, expect: { kind: "png" } },
      { name: "GetMap with a format that the server does not offer (saved project)", settings: "format image/jpeg in the layer source", requests: jpeg, expect: { kind: "error", code: "InvalidFormat", contains: "Use FORMAT=image/png" } },
      { name: "GetMap with a style that the layer does not have (saved project)", settings: "styles nosuchstyle in the layer source", requests: style, expect: { kind: "error", code: "StyleNotDefined", contains: "nosuchstyle" } },
    ]);
    console.log(`recorded ${count} requests`);
  }
  void before;
} finally {
  await recorded.stop();
  rmSync(work, { recursive: true, force: true });
}
const failed = results.filter((r) => !r.ok).length;
console.log(`${results.length - failed} of ${results.length} checks passed`);
process.exit(failed ? 1 : 0);
