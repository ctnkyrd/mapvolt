// What every browser test needs: a Mapvolt server that allows the origin of the test pages, a second page origin
// that it does not allow, and helpers that open a page and wait until the client has finished.
import { test as base, expect } from "@playwright/test";
import { startServer } from "../scripts/server.mjs";
import { startStatic } from "../scripts/static.mjs";
import { decodePng, overWhite } from "../scripts/picture.mjs";

export { expect };

export const test = base.extend({
  world: [
    async ({}, use) => {
      if (!process.env.MAPVOLT_TEST_DB) throw new Error("Set MAPVOLT_TEST_DB to a connection string of the seed database.");
      const allowed = await startStatic();
      const foreign = await startStatic();
      const mapvolt = await startServer({ origins: [allowed.origin] });
      await use({ mapvolt: mapvolt.url, allowed: allowed.origin, foreign: foreign.origin, serverLog: mapvolt.log });
      await mapvolt.stop();
      await allowed.close();
      await foreign.close();
    },
    { scope: "worker" },
  ],
});

/** Opens a test page and records what the page asks the Mapvolt server for. */
export async function openPage(page, world, file, params, { origin = world.allowed } = {}) {
  const wms = [];
  page.on("response", (response) => {
    if (!response.url().startsWith(world.mapvolt)) return;
    const request = response.request();
    wms.push({
      url: response.url(),
      status: response.status(),
      type: response.headers()["content-type"],
      responseHeaders: response.headers(),
      headers: () => request.allHeaders(), // what the browser sent
      body: () => response.body().catch(() => Buffer.alloc(0)),
    });
  });
  const consoleLines = [];
  page.on("console", (message) => consoleLines.push(`${message.type()}: ${message.text()}`));
  const failed = [];
  page.on("requestfailed", (request) => {
    if (request.url().startsWith(world.mapvolt)) failed.push({ url: request.url(), reason: request.failure()?.errorText });
  });
  const query = new URLSearchParams({ server: world.mapvolt });
  for (const [key, value] of Object.entries(params)) if (value !== undefined && value !== null) query.set(key, String(value));
  await page.goto(`${origin}/${file}?${query}`);
  return { wms, failed, consoleLines };
}

/** Waits until the client reports that nothing is loading, and two frames have passed. */
export async function settled(page, timeout = 30_000) {
  await page.waitForFunction(() => typeof window.isSettled === "function" && window.isSettled(), null, { timeout });
  await page.evaluate(() => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))));
  await page.waitForTimeout(150); // the last answers may still be on their way to the test
}

/** The picture of the map element as pixels of the screen. */
export async function screenshot(page) {
  return decodePng(await page.locator("#map").screenshot());
}

/** One GetMap straight from the server, over a white background. */
export async function referenceMap(world, { layers, bbox, width, height, version = "1.3.0", styles = "" }) {
  const crs = version === "1.1.1" ? "SRS" : "CRS";
  const url =
    `${world.mapvolt}/wms?SERVICE=WMS&VERSION=${version}&REQUEST=GetMap&LAYERS=${layers}&STYLES=${styles}` +
    `&${crs}=EPSG:3857&BBOX=${bbox.join(",")}&WIDTH=${width}&HEIGHT=${height}&FORMAT=image/png&TRANSPARENT=false`;
  const response = await fetch(url);
  if (response.headers.get("content-type") !== "image/png") throw new Error(`No picture: ${await response.text()}`);
  return overWhite(decodePng(Buffer.from(await response.arrayBuffer())));
}

// The web map grid of 256 pixel tiles, as every client in this folder counts it.
export const HALF = 20037508.342789244;
export const resolution = (z) => (2 * HALF) / 256 / 2 ** z;

/** The corner of a tile of level z that is nearest to the point: a centre that is a whole number of pixels. */
export function tileCorner(z, x, y) {
  const size = 256 * resolution(z);
  return [-HALF + Math.round((x + HALF) / size) * size, HALF - Math.round((HALF - y) / size) * size];
}
