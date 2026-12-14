// The client set-ups that the browser tests go through. "params" are the page parameters of pages/params.js.
// Leaflet gets format and transparent because its default format (JPEG) is refused on purpose; a test of that
// default is in errors.spec.mjs.
const leafletPng = { format: "image/png", transparent: "true" };

export const clients = [
  { id: "leaflet-1.1.1", title: "Leaflet 1.9.4, WMS 1.1.1", page: "leaflet.html", params: { ...leafletPng, version: "1.1.1" } },
  { id: "leaflet-1.3.0", title: "Leaflet 1.9.4, WMS 1.3.0", page: "leaflet.html", params: { ...leafletPng, version: "1.3.0" } },
  { id: "ol-tile-1.3.0", title: "OpenLayers 10.11.0 TileWMS, WMS 1.3.0", page: "openlayers.html", params: { mode: "tile", version: "1.3.0" } },
  { id: "ol-tile-1.1.1", title: "OpenLayers 10.11.0 TileWMS, WMS 1.1.1", page: "openlayers.html", params: { mode: "tile", version: "1.1.1" } },
  { id: "ol-image-1.3.0", title: "OpenLayers 10.11.0 ImageWMS, WMS 1.3.0", page: "openlayers.html", params: { mode: "image", version: "1.3.0" } },
  { id: "ol-image-1.1.1", title: "OpenLayers 10.11.0 ImageWMS, WMS 1.1.1", page: "openlayers.html", params: { mode: "image", version: "1.1.1" } },
  { id: "maplibre-1.3.0", title: "MapLibre GL JS 6.22.0, WMS 1.3.0", page: "maplibre.html", params: { version: "1.3.0" } },
  { id: "maplibre-1.1.1", title: "MapLibre GL JS 6.22.0, WMS 1.1.1", page: "maplibre.html", params: { version: "1.1.1" } },
  { id: "ol-tile-hidpi-1.3.0", title: "OpenLayers 10.11.0 TileWMS with serverType qgis, WMS 1.3.0", page: "openlayers.html", params: { mode: "tile", version: "1.3.0", serverType: "qgis" }, ratio2only: true },
];

// One client of each library for the longer tests (seams, panning, errors).
export const oneEach = clients.filter((c) => ["leaflet-1.3.0", "ol-tile-1.3.0", "ol-image-1.3.0", "maplibre-1.3.0"].includes(c.id));
