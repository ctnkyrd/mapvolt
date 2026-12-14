// MapLibre GL JS with a raster source and the {bbox-epsg-3857} placeholder, as its documentation shows for WMS.
import * as maplibregl from "/node_modules/maplibre-gl/dist/maplibre-gl.mjs";

const p = { ...window.pageParams, version: window.pageParams.version ?? "1.3.0" };
const log = window.pageLog;
const query =
  `SERVICE=WMS&VERSION=${p.version}&REQUEST=GetMap&FORMAT=${p.format ?? "image/png"}` +
  `&TRANSPARENT=${p.transparent ?? "true"}&LAYERS=${p.layers}&STYLES=${p.styles ?? ""}` +
  `&${p.version === "1.1.1" ? "SRS" : "CRS"}=EPSG:3857&WIDTH=${p.tileSize}&HEIGHT=${p.tileSize}&BBOX={bbox-epsg-3857}`;
const map = new maplibregl.Map({
  container: "map",
  // MapLibre counts zoom levels of 512 pixels, one less than the 256 pixel grid of the other two.
  zoom: p.z - 1,
  center: [0, 0],
  attributionControl: false,
  style: {
    version: 8,
    sources: { wms: { type: "raster", tiles: [`${p.server}/wms?${query}`], tileSize: p.tileSize } },
    layers: [{ id: "wms", type: "raster", source: "wms" }],
  },
});
// The centre is set in metres of the web map, without the library's own conversion of degrees.
const R = 6378137;
map.jumpTo({
  center: [(p.x / R) * (180 / Math.PI), (2 * Math.atan(Math.exp(p.y / R)) - Math.PI / 2) * (180 / Math.PI)],
});
map.on("idle", () => log.events.push("idle"));
map.on("error", (e) => log.events.push(`error ${e.error?.message ?? e.error}`));
map.on("sourcedata", (e) => {
  if (e.sourceId === "wms" && e.tile) log.events.push("tile");
});
window.maplibrePage = { map, maplibregl };
// Used by the tests: is everything that was asked for loaded or failed, and have the fades ended?
let idle = false;
map.on("idle", () => (idle = true));
map.on("movestart", () => (idle = false));
map.on("dataloading", () => (idle = false));
window.isSettled = () => idle && map.loaded() && !map.isMoving();
const toDegrees = (x, y) => [
  (x / R) * (180 / Math.PI),
  (2 * Math.atan(Math.exp(y / R)) - Math.PI / 2) * (180 / Math.PI),
];
window.setView = (x, y, z) => {
  idle = false;
  map.jumpTo({ center: toDegrees(x, y), zoom: z - 1 });
};
