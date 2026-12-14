// Records the requests that real client libraries send with their default settings, by running them in a headless
// browser against a Mapvolt server, and writes one file per client to recorded/. The expectation of each request
// is written here by hand, from the specification, and never taken from what the server answered.
//
//   node scripts/record.mjs            records Leaflet, OpenLayers and MapLibre GL JS
//   (OWSLib is recorded by python/record_owslib.py)
//
// The versions come from the installed packages, so a new lock file gives new recordings.
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import { chromium } from "@playwright/test";
import { clientsDir, startServer } from "./server.mjs";
import { startStatic, modulesDir } from "./static.mjs";

const version = (name) => JSON.parse(readFileSync(path.join(modulesDir(), name, "package.json"), "utf8")).version;
const PAGE_ORIGIN = "<page origin>"; // the replay puts the origin of its own test page here
const MOST_PER_SCENARIO = 3;

const png = { kind: "png" };
const jpegRefused = { kind: "error", code: "InvalidFormat", contains: "Use FORMAT=image/png" };

const view = { layers: "compass", z: 18, x: 3600128, y: 4800128, w: 512, h: 512 };
const scenarios = {
  leaflet: {
    client: "Leaflet",
    package: "leaflet",
    list: [
      { name: "tileLayer.wms with only the layer named", settings: "L.tileLayer.wms(url, { layers })", page: "leaflet.html", params: {}, expect: jpegRefused },
      { name: "tileLayer.wms with format image/png and transparent", settings: "{ layers, format: 'image/png', transparent: true }", page: "leaflet.html", params: { format: "image/png", transparent: "true" }, expect: png },
      { name: "tileLayer.wms with format image/png and version 1.3.0", settings: "{ layers, format: 'image/png', version: '1.3.0' }", page: "leaflet.html", params: { format: "image/png", version: "1.3.0" }, expect: png },
    ],
  },
  openlayers: {
    client: "OpenLayers",
    package: "ol",
    list: [
      { name: "TileWMS, defaults", settings: "new TileWMS({ url, params: { LAYERS } })", page: "openlayers.html", params: { mode: "tile" }, expect: png },
      { name: "TileWMS, version 1.1.1", settings: "params: { LAYERS, VERSION: '1.1.1' }", page: "openlayers.html", params: { mode: "tile", version: "1.1.1" }, expect: png },
      { name: "TileWMS on a screen of pixel ratio 2", settings: "defaults, devicePixelRatio 2", page: "openlayers.html", params: { mode: "tile" }, ratio: 2, expect: png },
      { name: "TileWMS with serverType qgis on a screen of pixel ratio 2", settings: "new TileWMS({ url, params: { LAYERS }, serverType: 'qgis' }), devicePixelRatio 2", page: "openlayers.html", params: { mode: "tile", serverType: "qgis" }, ratio: 2, expect: png },
      { name: "TileWMS with serverType geoserver on a screen of pixel ratio 2", settings: "serverType: 'geoserver', devicePixelRatio 2", page: "openlayers.html", params: { mode: "tile", serverType: "geoserver" }, ratio: 2, expect: png },
      { name: "ImageWMS on a screen of pixel ratio 2", settings: "defaults, devicePixelRatio 2", page: "openlayers.html", params: { mode: "image" }, ratio: 2, expect: png },
      { name: "ImageWMS, defaults (ratio 1.5)", settings: "new ImageWMS({ url, params: { LAYERS } })", page: "openlayers.html", params: { mode: "image" }, expect: png },
      { name: "ImageWMS, version 1.1.1", settings: "params: { LAYERS, VERSION: '1.1.1' }", page: "openlayers.html", params: { mode: "image", version: "1.1.1" }, expect: png },
      { name: "TileWMS asks for a layer that does not exist", settings: "defaults, LAYERS nosuchlayer", page: "openlayers.html", params: { mode: "tile", layers: "nosuchlayer" }, expect: { kind: "error", code: "LayerNotDefined", contains: "nosuchlayer" } },
    ],
  },
  maplibre: {
    client: "MapLibre GL JS",
    package: "maplibre-gl",
    list: [
      { name: "raster source with {bbox-epsg-3857}, WMS 1.3.0", settings: "tiles: [url with BBOX={bbox-epsg-3857}], tileSize: 256", page: "maplibre.html", params: { version: "1.3.0" }, expect: png },
      { name: "raster source with {bbox-epsg-3857}, WMS 1.1.1", settings: "same, with VERSION=1.1.1 and SRS", page: "maplibre.html", params: { version: "1.1.1" }, expect: png },
    ],
  },
};

const allowed = await startStatic();
const server = await startServer({ origins: [allowed.origin] });
const browser = await chromium.launch();
mkdirSync(path.join(clientsDir, "recorded"), { recursive: true });
try {
  for (const [id, group] of Object.entries(scenarios)) {
    const requests = [];
    for (const scenario of group.list) {
      const context = await browser.newContext({ viewport: { width: 800, height: 700 }, deviceScaleFactor: scenario.ratio ?? 1 });
      const page = await context.newPage();
      const seen = new Map();
      page.on("request", async (request) => {
        if (!request.url().startsWith(server.url)) return;
        const url = new URL(request.url());
        const headers = await request.allHeaders();
        // The query string exactly as it went on the wire.
        seen.set(url.search, {
          method: request.method(),
          path: url.pathname,
          query: url.search.slice(1),
          headers: Object.fromEntries(
            ["accept", "origin", "sec-fetch-dest", "sec-fetch-mode"].filter((k) => headers[k]).map((k) => [k, headers[k] === allowed.origin ? PAGE_ORIGIN : headers[k]]),
          ),
        });
      });
      const query = new URLSearchParams({ server: server.url });
      for (const [k, v] of Object.entries({ ...view, ...scenario.params })) query.set(k, String(v));
      await page.goto(`${allowed.origin}/${scenario.page}?${query}`);
      await page.waitForFunction(() => window.isSettled?.(), null, { timeout: 30_000 });
      await page.waitForTimeout(300);
      await context.close();
      const chosen = [...seen.entries()].sort(([a], [b]) => (a < b ? -1 : 1)).slice(0, MOST_PER_SCENARIO);
      for (const [, request] of chosen) requests.push({ name: scenario.name, settings: scenario.settings, ...request, expect: scenario.expect });
    }
    const file = path.join(clientsDir, "recorded", `${id}-${version(group.package)}.json`);
    writeFileSync(
      file,
      JSON.stringify(
        {
          client: group.client,
          version: version(group.package),
          source: "recorded",
          how: `The library ran in headless Chromium ${browser.version()} on a test page (pages/${scenarios[id].list[0].page}); the browser's requests to the server were logged. Only the options named under "settings" were set. The ${MOST_PER_SCENARIO} first requests of each set-up, sorted by query string, are kept.`,
          document: "documents/clients.yaml",
          requests,
        },
        null,
        2,
      ) + "\n",
    );
    console.log(`${path.basename(file)}: ${requests.length} requests`);
  }
} finally {
  await browser.close();
  await server.stop();
  await allowed.close();
}
