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
  expect(root.CRS).toEqual(["EPSG:3857"]);
  expect(root.EX_GeographicBoundingBox).toHaveLength(4);
  const layers = Object.fromEntries(root.Layer.map((l) => [l.Name, l]));
  expect(Object.keys(layers).sort()).toEqual(["compass", "parcels", "roads", "stops"]);
  expect(layers.compass.Style.map((s) => s.Name)).toEqual(["default", "night"]);
  const box = layers.compass.BoundingBox.find((b) => b.crs === "EPSG:3857");
  expect(box.extent).toEqual([3600029.9, 4800018.4, 3600230.1, 4800251.6]);
});
