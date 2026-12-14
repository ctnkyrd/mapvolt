// OpenLayers with TileWMS or ImageWMS, in the default projection EPSG:3857. Only the options that the page address
// names are set; everything else is the default of the library.
(() => {
  const p = window.pageParams;
  const log = window.pageLog;
  const params = { LAYERS: p.layers };
  if (p.version !== null) params.VERSION = p.version;
  if (p.styles !== null) params.STYLES = p.styles;
  if (p.format !== null) params.FORMAT = p.format;
  if (p.transparent !== null) params.TRANSPARENT = p.transparent;
  const common = { url: `${p.server}/wms`, params };
  if (p.serverType !== null) common.serverType = p.serverType;
  if (p.crossOrigin !== null) common.crossOrigin = p.crossOrigin === "" ? "anonymous" : p.crossOrigin;
  let source;
  if (p.mode === "image") {
    source = new ol.source.ImageWMS({ ...common, ratio: p.ratio });
    source.on("imageloadstart", () => log.events.push("loadstart"));
    source.on("imageloadend", () => log.events.push("loadend"));
    source.on("imageloaderror", () => log.events.push("loaderror"));
  } else {
    source = new ol.source.TileWMS(common);
    source.on("tileloadstart", () => log.events.push("loadstart"));
    source.on("tileloadend", () => log.events.push("loadend"));
    source.on("tileloaderror", () => log.events.push("loaderror"));
  }
  const layer = p.mode === "image" ? new ol.layer.Image({ source }) : new ol.layer.Tile({ source });
  const map = new ol.Map({
    target: "map",
    layers: [layer],
    view: new ol.View({
      center: [p.x, p.y],
      resolution: 156543.03392804097 / 2 ** p.z,
    }),
    controls: [],
    interactions: ol.interaction.defaults.defaults({ zoomAnimationDuration: 0 }),
  });
  let pending = 0;
  source.on(p.mode === "image" ? "imageloadstart" : "tileloadstart", () => pending++);
  source.on(p.mode === "image" ? ["imageloadend", "imageloaderror"] : ["tileloadend", "tileloaderror"], () => pending--);
  let rendered = false;
  map.on("movestart", () => (rendered = false));
  map.on("rendercomplete", () => {
    log.events.push("rendercomplete");
    rendered = true;
  });
  window.olPage = { map, source, layer, ol };
  // Used by the tests: is everything that was asked for loaded or failed, and drawn?
  window.isSettled = () => pending === 0 && rendered;
  window.setView = (x, y, z) => {
    rendered = false;
    map.getView().setCenter([x, y]);
    map.getView().setResolution(156543.03392804097 / 2 ** z);
  };
})();
