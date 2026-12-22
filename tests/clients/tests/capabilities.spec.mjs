// OpenLayers reads the Capabilities with its own parser (ol/format/WMSCapabilities). The page asks for the document
// as the OpenLayers example "WMS capabilities" does, with the two parameters SERVICE and REQUEST.
import { expect, openPage, test } from "./fixtures.mjs";

test("OpenLayers 10.11.0 reads the Capabilities: version, layers, styles, CRS and boxes", async ({ page, world }) => {
  await openPage(page, world, "openlayers.html", { layers: "compass" });
  const capabilities = await page.evaluate(async (url) => {
    const text = await (await fetch(`${url}/wms?SERVICE=WMS&REQUEST=GetCapabilities`)).text();
    return new window.ol.format.WMSCapabilities().read(text);
  }, world.mapvolt);

  expect(capabilities.version).toBe("1.3.0");
  expect(capabilities.Service.Title).toBe("Client tests");
  expect(capabilities.Capability.Request.GetMap.Format).toEqual(["image/png"]);
  const root = capabilities.Capability.Layer;
  expect(root.CRS).toEqual(["EPSG:3857", "EPSG:4326", "CRS:84"]);
  expect(root.EX_GeographicBoundingBox).toHaveLength(4);
  const layers = Object.fromEntries(root.Layer.map((l) => [l.Name, l]));
  expect(Object.keys(layers).sort()).toEqual(["compass", "parcels", "roads", "stops"]);
  expect(layers.compass.Style.map((s) => s.Name)).toEqual(["default", "night"]);
  const box = layers.compass.BoundingBox.find((b) => b.crs === "EPSG:3857");
  expect(box.extent).toEqual([3600029.9, 4800018.4, 3600230.1, 4800251.6]);
  // The same box by ST_Transform of PostGIS 3.7.0. OpenLayers gives the numbers as they stand in the document:
  // north first in EPSG:4326, east first in CRS:84.
  const [west, south, east, north] = [32.339618824573, 39.544839639085, 32.341417251772, 39.546455031123];
  for (const [crs, corners] of [["EPSG:4326", [south, west, north, east]], ["CRS:84", [west, south, east, north]]]) {
    const { extent } = layers.compass.BoundingBox.find((b) => b.crs === crs);
    corners.forEach((corner, i) => expect(extent[i], `${crs}, number ${i + 1}`).toBeCloseTo(corner, 9));
  }
});
