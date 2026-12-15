// OpenLayers 10.11.0 reads features from /wfs. The page is served from another origin than the server, so every
// answer needs CORS. A VectorSource with GeoJSON reads a layer of 676 polygons in pages of 25, and the stops inside the
// box of the view. Every key must arrive once: OpenLayers hides a row that arrives twice (a feature with the same id is
// not added again), so the keys are counted on what the loader received, and not on what the source holds.
// What the layers must hold comes from PostgreSQL (scripts/postgres.mjs).
import path from "node:path";
import { expect, test as base } from "./fixtures.mjs";
import { clientsDir, startServer } from "../scripts/server.mjs";
import { startStatic } from "../scripts/static.mjs";
import { keys, query } from "../scripts/postgres.mjs";

const test = base.extend({
  wfs: [
    async ({}, use) => {
      const allowed = await startStatic();
      const foreign = await startStatic();
      const server = await startServer({ document: path.join(clientsDir, "documents", "wfs.yaml"), origins: [allowed.origin] });
      await use({ server: server.url, allowed: allowed.origin, foreign: foreign.origin });
      await server.stop();
      await allowed.close();
      await foreign.close();
    },
    { scope: "worker" },
  ],
});

/** Opens pages/wfs-openlayers.html and waits until the source has finished or failed. */
async function open(page, wfs, params, origin = wfs.allowed) {
  const answers = [];
  page.on("response", (response) => {
    if (response.url().startsWith(`${wfs.server}/wfs`)) answers.push({ status: response.status(), allow: response.headers()["access-control-allow-origin"] });
  });
  const search = new URLSearchParams({ server: wfs.server, w: "700", h: "700", ...params });
  await page.goto(`${origin}/wfs-openlayers.html?${search}`);
  await page.waitForFunction(() => window.wfsPage?.finished === true, null, { timeout: 60_000 });
  const seen = await page.evaluate(() => ({ ...window.wfsPage, result: window.wfsResult() }));
  return { answers, seen };
}

const sorted = (list) => [...list].map(String).sort();

test("OpenLayers reads all 676 parcels over pages, each key once, and the extent of PostGIS", async ({ page, wfs }) => {
  const expected = await keys("cadastre.parcels", "id");
  const [extent] = (await query("select ST_XMin(e), ST_YMin(e), ST_XMax(e), ST_YMax(e) from (select ST_Extent(geom) as e from cadastre.parcels) t")).map((r) => r.map(Number));
  const { answers, seen } = await open(page, wfs, { layer: "parcels", mode: "pages", count: "25" });
  expect(seen.errors).toEqual([]);
  expect(seen.pages.length).toBe(Math.ceil(expected.length / 25));
  expect(seen.pages.every((p) => p.returned === p.numberReturned)).toBe(true);
  expect(sorted(seen.received)).toEqual(sorted(expected)); // every key once: a repeat shows here, not in the source
  expect(sorted(seen.result.keys)).toEqual(sorted(expected));
  expect(seen.result.types).toEqual(["Polygon"]);
  // GeoJSON is in degrees, east first; OpenLayers turns them into EPSG:3857 metres. Nine decimals are 0.0001 m.
  seen.result.extent.forEach((v, i) => expect(Math.abs(v - extent[i])).toBeLessThan(0.01));
  // Every page carried the header that lets this page read it.
  expect(answers.length).toBe(seen.pages.length);
  expect(answers.every((a) => a.status === 200 && a.allow === wfs.allowed)).toBe(true);
});

test("OpenLayers with the bbox strategy reads the stops inside the box of the view, each once, in pages", async ({ page, wfs }) => {
  const { answers, seen } = await open(page, wfs, { layer: "stops", mode: "bbox", count: "25", x: "3600512", y: "4800512", z: "17", w: "500", h: "500" });
  expect(seen.errors).toEqual([]);
  expect(seen.extents.length).toBe(1); // one view, one box (the view of 500 px and the 100 px that OpenLayers adds on each side)
  const [minx, miny, maxx, maxy] = seen.extents[0];
  const inside = (await query(`select stop_code from transit.stops where geom && ST_MakeEnvelope(${minx}, ${miny}, ${maxx}, ${maxy}, 3857) order by 1`)).map((r) => r[0]);
  expect(inside.length, "the box must hold more than one page and not all of the 80 stops").toBeGreaterThan(25);
  expect(inside.length).toBeLessThan(80);
  expect(seen.pages.length).toBe(Math.ceil(inside.length / 25));
  expect(sorted(seen.received)).toEqual(sorted(inside));
  expect(sorted(seen.result.keys)).toEqual(sorted(inside));
  expect(seen.result.types).toEqual(["Point"]);
  expect(answers.every((a) => a.allow === wfs.allowed)).toBe(true);
});

test("a page of another origin reads nothing: the browser blocks the answers", async ({ page, wfs }) => {
  const { answers, seen } = await open(page, wfs, { layer: "stops", mode: "pages", count: "25" }, wfs.foreign);
  expect(seen.received).toEqual([]);
  expect(seen.result.keys).toEqual([]);
  expect(seen.errors.join(" ")).toMatch(/featuresloaderror|Failed to fetch/);
  expect(answers.every((a) => a.allow === undefined)).toBe(true); // the server did not name the foreign origin
});

test("a plain url source on a layer of several pages fails with an error, not with a short map", async ({ page, wfs }) => {
  const { seen } = await open(page, wfs, { layer: "stops", mode: "url" });
  expect(seen.errors).toContain("featuresloaderror");
  expect(seen.result.keys).toEqual([]);
  // The page can read why, because errors carry the CORS header too.
  const answer = await page.evaluate(async (url) => {
    const response = await fetch(url);
    return { status: response.status, text: await response.text() };
  }, `${wfs.server}/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:stops&OUTPUTFORMAT=application/geo%2Bjson`);
  expect(answer.status).toBe(400);
  expect(answer.text).toContain("send COUNT and read on with STARTINDEX");
});
