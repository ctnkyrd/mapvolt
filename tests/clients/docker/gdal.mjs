// GDAL through its WMS driver, in a container, against a Mapvolt server with the seed tables.
//
//   MAPVOLT_TEST_DB=... node docker/gdal.mjs [--record]
//
// Reads the Capabilities (the address has no version: the driver asks for 1.1.1), opens a layer through the
// driver, writes a picture and compares known pixels. With --record the requests of GDAL, logged by the proxy, are
// written to recorded/. The image is pinned by digest; the version it holds is printed.
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { decodePng, hex, pixel } from "../scripts/picture.mjs";
import { pull, requireFreeSpace, run, startRecorded, writeRecording } from "./common.mjs";

// GDAL 3.14.0dev of 13 December 2026, image for arm64 and x86-64.
const IMAGE = "ghcr.io/osgeo/gdal@sha256:d13e18fd6cae2325da625c1e80ea88d65dcd3ead6b1f81762d2aa3a16c459eb4";
if ((await run("gdal-present", IMAGE, ["gdalinfo", "--version"])).status !== 0) pull({ ref: IMAGE });

const work = mkdtempSync(path.join(tmpdir(), "mapvolt-gdal-"));
const recorded = await startRecorded(path.join(work, "requests.jsonl"));
const results = [];
const check = (name, ok, detail = "") => {
  results.push({ name, ok });
  console.log(`${ok ? "ok  " : "FAIL"} ${name}${ok ? "" : `: ${detail}`}`);
};
const gdal = (name, args) => run(name, IMAGE, args, { volumes: [`${work}:/out`] });
const scenarios = [];
const scenario = async (name, settings, expect, action) => {
  const before = recorded.requests().length;
  const out = await action();
  scenarios.push({ name, settings, expect, requests: recorded.requests().slice(before) });
  return out;
};

try {
  console.log((await gdal("gdal-version", ["gdalinfo", "--version"])).stdout.trim());
  const wms = `${recorded.base}/wms?`;

  // 1. Capabilities, no version in the address.
  const info = await scenario("Capabilities for gdalinfo WMS:<url>", "gdalinfo \"WMS:http://host/wms?\"", { kind: "capabilities", version: "1.1.1" }, () =>
    gdal("gdal-caps", ["gdalinfo", `WMS:${wms}`]),
  );
  const names = [...info.stdout.matchAll(/SUBDATASET_\d+_NAME=(.*)/g)].map((m) => m[1]);
  const layers = names.map((n) => n.match(/LAYERS=([^&]*)/)?.[1]);
  check("GDAL lists the four layers as subdatasets", JSON.stringify(layers) === JSON.stringify(["compass", "parcels", "roads", "stops"]), info.stdout + info.stderr);
  const first = recorded.requests()[0];
  check("GDAL asked for the Capabilities with VERSION=1.1.1", /VERSION=1\.1\.1/i.test(first.query), first.query);
  const compass = names[0];
  const bbox = compass.match(/BBOX=([^&]*)/)[1].split(",").map(Number);

  // Picture of the layer: its own box, 400 x 466 pixels.
  const [minx, miny, maxx, maxy] = bbox;
  const [width, height] = [400, 466];
  const translate = (name, subdataset, output) =>
    gdal(name, ["gdal_translate", "-q", "-of", "PNG", subdataset, "-projwin", String(minx), String(maxy), String(maxx), String(miny), "-outsize", String(width), String(height), `/out/${output}`]);

  // 2. The subdataset as GDAL names it has no FORMAT, so GDAL asks for JPEG: our text must reach the user.
  const jpeg = await scenario("gdal_translate of the subdataset exactly as GDAL names it", "no FORMAT in the name, so GDAL's default image/jpeg", { kind: "error", code: "InvalidFormat", contains: "Use FORMAT=image/png" }, () =>
    translate("gdal-default", compass, "default.png"),
  );
  check("GDAL's default (JPEG) fails and shows our text 'Use FORMAT=image/png'", jpeg.status !== 0 && /Use FORMAT=image\/png/.test(jpeg.stderr) && /InvalidFormat/.test(jpeg.stderr), jpeg.stderr);

  // 3. With FORMAT=image/png: version 1.1.1 and 1.3.0.
  const picture = (file) => decodePng(readFileSync(path.join(work, file)));
  const shapesOk = (file) => {
    const p = picture(file);
    const at = (X, Y) => hex(pixel(p, Math.floor(((X - minx) / (maxx - minx)) * width), Math.floor(((maxy - Y) / (maxy - miny)) * height)));
    return {
      size: p.width === width && p.height === height,
      northWest: at(3600060, 4800220),
      southEast: at(3600190, 4800045),
      between: at(3600120, 4800130),
      up: Math.floor(((maxy - 4800220) / (maxy - miny)) * height) < Math.floor(((maxy - 4800045) / (maxy - miny)) * height),
    };
  };
  for (const [version, label] of [["1.1.1", "SRS"], ["1.3.0", "CRS"]]) {
    const name = version === "1.1.1" ? compass : compass.replace("VERSION=1.1.1", "VERSION=1.3.0").replace("SRS=", "CRS=");
    const file = `compass-${version}.png`;
    const r = await scenario(`gdal_translate with FORMAT=image/png, WMS ${version}`, `subdataset name with FORMAT=image/png${version === "1.3.0" ? ", VERSION=1.3.0 and CRS= edited in" : ""}`, { kind: "png" }, () =>
      translate(`gdal-${version}`, `${name}&FORMAT=image/png`, file),
    );
    if (r.status !== 0) {
      check(`WMS ${version}: picture written`, false, r.stderr);
      continue;
    }
    const s = shapesOk(file);
    check(`WMS ${version} (${label}): size ${width} x ${height}`, s.size);
    check(`WMS ${version}: north-west square and south-east rectangle are red (#d02010), the place between is white`, s.northWest === "#d02010" && s.southEast === "#d02010" && s.between === "#ffffff", JSON.stringify(s));
    check(`WMS ${version}: north is up`, s.up);
  }

  // 4. A layer that does not exist.
  const wrong = await scenario("gdal_translate of a layer that does not exist", "LAYERS=nosuchlayer, FORMAT=image/png", { kind: "error", code: "LayerNotDefined", contains: "nosuchlayer" }, () =>
    translate("gdal-wrong", `${compass.replace("LAYERS=compass", "LAYERS=nosuchlayer")}&FORMAT=image/png`, "wrong.png"),
  );
  check("An unknown layer fails and GDAL shows our text", wrong.status !== 0 && /LayerNotDefined/.test(wrong.stderr) && /nosuchlayer/.test(wrong.stderr), wrong.stderr);

  if (process.argv.includes("--record")) {
    const version = (await gdal("gdal-version", ["gdalinfo", "--version"])).stdout.match(/GDAL (\S+?),/)[1].replace(/-.*/, "");
    const count = await writeRecording(`gdal-${version}.json`, {
      client: "GDAL WMS driver",
      version: `${version} (image pinned by digest in docker/gdal.mjs)`,
      how: "GDAL ran in a container; a proxy between it and the server logged every request. The query is kept as GDAL sent it, with the proxy address replaced by <server>.",
    }, scenarios);
    console.log(`recorded ${count} requests`);
  }
} finally {
  await recorded.stop();
  rmSync(work, { recursive: true, force: true });
}
const failed = results.filter((r) => !r.ok).length;
console.log(`${results.length - failed} of ${results.length} checks passed`);
process.exit(failed ? 1 : 0);
