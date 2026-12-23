// CORS with the configured origin works and without it fails. The test page is served from two origins: the one in
// server.cors and another one. What breaks without CORS depends on the client: a plain <img> tile (Leaflet and
// OpenLayers by default) needs no CORS to be drawn, but a client that reads the pixels (crossOrigin) or fetches
// the picture (MapLibre GL JS) does. Both are checked.
import { expect, openPage, screenshot, settled, test } from "./fixtures.mjs";
import { hex, pixel } from "../scripts/picture.mjs";
import { onScreen, shapes } from "./shapes.mjs";

const view = { z: 18, x: 3600128, y: 4800128, w: 512, h: 512 };
const png = { format: "image/png", transparent: "true" };

const cases = [
  { name: "Leaflet 1.9.4 with default image tags", page: "leaflet.html", params: { ...png, version: "1.3.0" }, needsCors: false },
  { name: "Leaflet 1.9.4 with crossOrigin", page: "leaflet.html", params: { ...png, version: "1.3.0", crossOrigin: "" }, needsCors: true },
  { name: "OpenLayers 10.11.0 TileWMS with default image tags", page: "openlayers.html", params: { mode: "tile" }, needsCors: false },
  { name: "OpenLayers 10.11.0 TileWMS with crossOrigin anonymous", page: "openlayers.html", params: { mode: "tile", crossOrigin: "" }, needsCors: true },
  { name: "OpenLayers 10.11.0 ImageWMS with crossOrigin anonymous", page: "openlayers.html", params: { mode: "image", crossOrigin: "" }, needsCors: true },
  { name: "MapLibre GL JS 6.22.0 (fetches the pictures)", page: "maplibre.html", params: {}, needsCors: true },
];

async function drawn(page) {
  const picture = await screenshot(page);
  const box = onScreen(shapes.northWest, { ...view, cx: view.x, cy: view.y });
  return hex(pixel(picture, Math.floor((box.left + box.right) / 2), Math.floor((box.top + box.bottom) / 2))) === "#d02010";
}

for (const c of cases) {
  test(`${c.name}: with the allowed origin the map is drawn`, async ({ page, world }) => {
    const { wms } = await openPage(page, world, c.page, { ...c.params, layers: "compass", ...view });
    await settled(page);
    expect(await drawn(page)).toBe(true);
    const answer = wms.find((r) => r.type === "image/png");
    if (c.needsCors) {
      // A request that needs CORS carries the origin, and the answer allows exactly that origin.
      expect((await answer.headers()).origin).toBe(world.allowed);
      expect(answer.responseHeaders["access-control-allow-origin"]).toBe(world.allowed);
    }
    expect((await page.evaluate(() => window.pageLog.events)).filter((e) => /error/.test(e))).toEqual([]);
  });

  test(`${c.name}: with another origin ${c.needsCors ? "the map fails" : "the map is drawn anyway"}`, async ({ page, world }) => {
    await openPage(page, world, c.page, { ...c.params, layers: "compass", ...view }, { origin: world.foreign });
    await settled(page);
    const events = await page.evaluate(() => window.pageLog.events);
    const consoleLines = await page.evaluate(() => window.pageLog.console);
    if (c.needsCors) {
      expect(await drawn(page)).toBe(false);
      expect(events.filter((e) => /error/.test(e)).length, `events: ${events.join(", ")}`).toBeGreaterThan(0);
    } else {
      expect(await drawn(page)).toBe(true);
    }
    test.info().annotations.push({ type: "events", description: `${events.slice(0, 3).join(", ")}; console: ${consoleLines.slice(0, 1).join("")}` });
  });
}

test("a page of the allowed origin can send a request with its own header, and read the headers of the answer", async ({ page, world }) => {
  await page.goto(`${world.allowed}/params.js`);
  const result = await page.evaluate(async (url) => {
    const response = await fetch(`${url}/wms?SERVICE=WMS&REQUEST=GetCapabilities`, { headers: { "X-Test": "1" } });
    return {
      status: response.status,
      revision: response.headers.get("Mapvolt-Revision"),
      timing: response.headers.get("Server-Timing"),
      expose: response.headers.get("Access-Control-Expose-Headers"),
    };
  }, world.mapvolt);
  expect(result.status).toBe(200);
  expect(result.revision).toBe("0"); // a server with --config has no stored revisions
  expect(result.timing).toMatch(/parse;dur=/); // a header that the server exposes on purpose
});

test("a page of another origin cannot read the answer, and the browser's check of the preflight fails", async ({ page, world }) => {
  await page.goto(`${world.foreign}/params.js`);
  const result = await page.evaluate(async (url) => {
    try {
      await fetch(`${url}/wms?SERVICE=WMS&REQUEST=GetCapabilities`, { headers: { "X-Test": "1" } });
      return "read";
    } catch (error) {
      return `blocked: ${error.message}`;
    }
  }, world.mapvolt);
  expect(result).toMatch(/^blocked/);
});
