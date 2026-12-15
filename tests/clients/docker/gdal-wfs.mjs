// GDAL (ogr2ogr, WFS driver) reads the features of /wfs into a GeoPackage, in a container.
//
//   MAPVOLT_TEST_DB=... node docker/gdal-wfs.mjs
//
// The server is the one of documents/wfs.yaml: a page holds 30 features, so every layer arrives in several pages.
// The expected keys and counts come from PostgreSQL (scripts/postgres.mjs), never from the server.
// The image is the one of docker/gdal.mjs, pinned by digest. It is never pulled unless CLIENTS_PULL=1 is set; otherwise
// a missing image stops the test and says what to run.
import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { clientsDir } from "../scripts/server.mjs";
import { keys, query } from "../scripts/postgres.mjs";
import { pull, run, startRecorded } from "./common.mjs";

const IMAGE = "ghcr.io/osgeo/gdal@sha256:d13e18fd6cae2325da625c1e80ea88d65dcd3ead6b1f81762d2aa3a16c459eb4";
const PAGE = 30;
// `docker run` would pull a missing image by itself, so the image is looked up first.
if (spawnSync("docker", ["image", "inspect", IMAGE], { stdio: "ignore" }).status !== 0) {
  if (process.env.CLIENTS_PULL !== "1") {
    console.error(`The image is not here. Pull it by hand, or set CLIENTS_PULL=1:\n  docker pull ${IMAGE}`);
    process.exit(2);
  }
  // The image is named by digest, so this is the one that was tested. pull() first checks the free space of Docker.
  pull({ ref: IMAGE });
}

// Docker Desktop (macOS, Windows) reaches the host by name. On Linux the container shares the network of the host.
const linux = process.platform === "linux";
const work = mkdtempSync(path.join(tmpdir(), "mapvolt-gdal-wfs-"));
const recorded = await startRecorded(path.join(work, "requests.jsonl"), { document: path.join(clientsDir, "documents", "wfs.yaml") });
const base = linux ? recorded.local : recorded.base;
const results = [];
const check = (name, ok, detail = "") => {
  results.push({ name, ok });
  console.log(`${ok ? "ok  " : "FAIL"} ${name}${ok ? "" : `: ${detail}`}`);
};
const gdal = (name, args) => run(name, IMAGE, args, { volumes: [`${work}:/out`], network: linux ? "host" : undefined });
const source = `WFS:${base}/wfs`;
const sorted = (list) => [...list].map(String).sort();
const same = (a, b) => JSON.stringify(sorted(a)) === JSON.stringify(sorted(b));

// What the table holds, from PostgreSQL. A box in the metres of EPSG:3857 with a fraction, so that no point lies on its edge.
const layers = [
  { name: "stops", table: "transit.stops", key: "stop_code", type: "Point" },
  { name: "parcels", table: "cadastre.parcels", key: "id", type: "Polygon" },
  { name: "roads", table: "osm.roads", key: "id", type: "LineString" },
];
const box = [3600200.5, 4800300.5, 3600700.5, 4800800.5];
const envelope = `ST_MakeEnvelope(${box.join(",")}, 3857)`;

const info = async (name, file) => JSON.parse((await gdal(`gdal-wfs-info-${name}`, ["ogrinfo", "-json", "-so", `/out/${file}`])).stdout).layers[0];
const keysOf = async (name, file, key) => (await gdal(`gdal-wfs-keys-${name}`, ["ogr2ogr", "-f", "CSV", "/vsistdout/", `/out/${file}`, "-select", key])).stdout.split("\n").slice(1).filter(Boolean);
/** GetFeature requests that asked for features (not for a count) since the mark, as the numbers of STARTINDEX. */
const pagesSince = (mark, name) =>
  recorded.requests().slice(mark).filter((r) => new RegExp(`TYPENAMES?=mapvolt(:|%3A)${name}\\b`, "i").test(r.query) && /GetFeature/i.test(r.query) && !/RESULTTYPE=hits/i.test(r.query))
    .map((r) => Number(/STARTINDEX=(\d+)/i.exec(r.query)?.[1] ?? 0));

try {
  console.log((await gdal("gdal-wfs-version", ["gdalinfo", "--version"])).stdout.trim());
  for (const layer of layers) {
    const expected = await keys(layer.table, layer.key);
    const pages = Math.ceil(expected.length / PAGE);

    // 1. The whole layer, without -nlt: every key once, in several pages, and the plain type of the geometry.
    let mark = recorded.requests().length;
    const copy = await gdal(`gdal-wfs-${layer.name}`, ["ogr2ogr", "-f", "GPKG", `/out/${layer.name}.gpkg`, source, `mapvolt:${layer.name}`]);
    const starts = new Set(pagesSince(mark, layer.name));
    check(`${layer.name}: ogr2ogr ends well and says nothing bad`, copy.status === 0 && !/ERROR|Warning/i.test(copy.stderr), copy.stderr);
    const got = await keysOf(layer.name, `${layer.name}.gpkg`, layer.key);
    check(`${layer.name}: all ${expected.length} keys of PostgreSQL arrive, each once (${got.length} rows)`, same(got, expected), `missing or repeated; first rows ${got.slice(0, 5)}`);
    check(`${layer.name}: GDAL asked for ${pages} pages (STARTINDEX ${[...starts].sort((a, b) => a - b)})`, starts.size >= pages && [...starts].every((s) => s % PAGE === 0), `${[...starts]}`);
    const plain = (await info(layer.name, `${layer.name}.gpkg`)).geometryFields?.[0];
    check(`${layer.name}: without -nlt the type is ${layer.type}`, plain?.type === layer.type, JSON.stringify(plain?.type));
    check(`${layer.name}: the reference system is EPSG:3857`, plain?.coordinateSystem?.projjson?.id?.code === 3857, JSON.stringify(plain?.coordinateSystem?.projjson?.id));

    // 2. -spat: a box in the system of the layer. GDAL sends it to the server and then tests the shapes itself, so the result
    // is what PostGIS says for ST_Intersects with the same box.
    const inside = (await query(`select ${layer.key} from ${layer.table} where ST_Intersects(geom, ${envelope}) order by 1`)).map((r) => r[0]);
    check(`${layer.name}: the box holds some rows and not all (${inside.length} of ${expected.length})`, inside.length > 0 && inside.length < expected.length);
    mark = recorded.requests().length;
    const spat = await gdal(`gdal-wfs-spat-${layer.name}`, ["ogr2ogr", "-f", "GPKG", `/out/${layer.name}-spat.gpkg`, source, `mapvolt:${layer.name}`, "-spat", ...box.map(String)]);
    // GDAL 3.14 sends the box inside FILTER (fes:BBOX); an older one sent BBOX=. Either is a box for the server.
    const asked = recorded.requests().slice(mark).filter((r) => /BBOX=|%3CBBOX%3E/i.test(r.query)).length;
    check(`${layer.name}: -spat ends well and GDAL sent its box (${asked} requests)`, spat.status === 0 && asked > 0, spat.stderr);
    const inBox = await keysOf(`${layer.name}-spat`, `${layer.name}-spat.gpkg`, layer.key);
    check(`${layer.name}: -spat gives the ${inside.length} rows of PostGIS, each once`, same(inBox, inside), `got ${inBox.length}`);

    // 3. -t_srs: the same rows in degrees. The extent must be the one that PostGIS computes, east first.
    const degrees = await gdal(`gdal-wfs-srs-${layer.name}`, ["ogr2ogr", "-f", "GPKG", `/out/${layer.name}-4326.gpkg`, source, `mapvolt:${layer.name}`, "-t_srs", "EPSG:4326"]);
    check(`${layer.name}: -t_srs EPSG:4326 ends well`, degrees.status === 0, degrees.stderr);
    const moved = (await info(`${layer.name}-4326`, `${layer.name}-4326.gpkg`)).geometryFields?.[0];
    const [box4326] = await query(`select ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e) from (select ST_Extent(ST_Transform(geom, 4326)) as e from ${layer.table}) t`);
    const want = box4326.map(Number);
    const near = moved?.extent?.length === 4 && moved.extent.every((v, i) => Math.abs(v - want[i]) < 1e-6);
    check(`${layer.name}: -t_srs gives EPSG:4326 and the extent of PostGIS`, moved?.coordinateSystem?.projjson?.id?.code === 4326 && near, `${JSON.stringify(moved?.extent)} against ${want}`);
    check(`${layer.name}: -t_srs keeps all ${expected.length} keys, each once`, same(await keysOf(`${layer.name}-4326`, `${layer.name}-4326.gpkg`, layer.key), expected));
  }
} finally {
  await recorded.stop();
  try {
    rmSync(work, { recursive: true, force: true, maxRetries: 2 });
  } catch {
    // files written by the container may belong to root on Linux; the runner is thrown away anyway
  }
}
const failed = results.filter((r) => !r.ok).length;
console.log(`${results.length - failed} of ${results.length} checks passed`);
process.exit(failed ? 1 : 0);
