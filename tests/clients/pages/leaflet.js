// Leaflet with L.tileLayer.wms. Only the options that the page address names are set; everything else is the
// default of the library, so that the requests are the ones a user gets from the example in its manual.
(() => {
  const p = window.pageParams;
  const log = window.pageLog;
  const map = L.map("map", { zoomControl: false, attributionControl: false, zoomAnimation: false, fadeAnimation: false, markerZoomAnimation: false });
  const options = { layers: p.layers };
  if (p.version !== null) options.version = p.version;
  if (p.styles !== null) options.styles = p.styles;
  if (p.format !== null) options.format = p.format;
  if (p.transparent !== null) options.transparent = p.transparent === "true";
  if (p.tileSize !== 256) options.tileSize = p.tileSize;
  if (p.crossOrigin !== null) options.crossOrigin = p.crossOrigin === "" ? true : p.crossOrigin;
  const layer = L.tileLayer.wms(`${p.server}/wms`, options);
  layer.on("loading", () => log.events.push("loading"));
  layer.on("load", () => log.events.push("load"));
  layer.on("tileerror", (e) => log.events.push(`tileerror ${e.coords.z}/${e.coords.x}/${e.coords.y}`));
  layer.on("tileload", () => log.events.push("tileload"));
  // Leaflet says "loading" when the first tile of a batch starts and "load" when all of them are done or failed.
  let loaded = false;
  layer.on("loading", () => (loaded = false));
  layer.on("load", () => (loaded = true));
  layer.addTo(map);
  map.setView(L.CRS.EPSG3857.unproject(L.point(p.x, p.y)), p.z, { animate: false });
  window.leafletPage = { map, layer, L };
  // Used by the tests: is everything that was asked for loaded or failed?
  window.isSettled = () => loaded;
  window.setView = (x, y, z) => map.setView(L.CRS.EPSG3857.unproject(L.point(x, y)), z, { animate: false });
})();
