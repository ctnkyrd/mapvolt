// Reads the settings of a test page from its address. Every page takes the same names:
//   server    address of the Mapvolt server, without a path
//   layers    layer names, comma separated
//   styles    style names, comma separated (default: none, the clients' default)
//   version   WMS version; left out means the default of the client
//   format    image format; left out means the client's default
//   transparent  "true" or "false"; left out means the client's default
//   z         zoom level of the 256 pixel web map grid (the level that OpenLayers and Leaflet count)
//   x, y      centre of the map in EPSG:3857 metres
//   w, h      size of the map in CSS pixels
//   mode      OpenLayers only: "tile" (TileWMS) or "image" (ImageWMS)
//   serverType  OpenLayers only: "geoserver", "mapserver", "qgis" or "carmentaserver"; with it TileWMS asks for
//             pictures as large as the screen ratio says, and names the dpi
//   ratio     OpenLayers only: ratio of ImageWMS (default 1.5)
//   delay     log lines of the page are always kept; this is unused by the pages themselves
window.pageParams = (() => {
  const q = new URLSearchParams(location.search);
  const number = (name, fallback) => (q.has(name) ? Number(q.get(name)) : fallback);
  return {
    server: q.get("server") ?? "",
    layers: q.get("layers") ?? "compass",
    styles: q.get("styles"),
    version: q.get("version"),
    format: q.get("format"),
    transparent: q.get("transparent"),
    z: number("z", 18),
    x: number("x", 3600128),
    y: number("y", 4800128),
    w: number("w", 512),
    h: number("h", 512),
    mode: q.get("mode") ?? "tile",
    ratio: number("ratio", 1.5),
    tileSize: number("tileSize", 256),
    crossOrigin: q.get("crossOrigin"),
    serverType: q.get("serverType"),
  };
})();

// What the page saw, for the tests to read.
window.pageLog = { events: [], errors: [], console: [] };
window.addEventListener("error", (e) => window.pageLog.errors.push(String(e.message)));
for (const level of ["log", "warn", "error"]) {
  const original = console[level].bind(console);
  console[level] = (...args) => {
    window.pageLog.console.push(`${level}: ${args.map(String).join(" ")}`);
    original(...args);
  };
}

// The size of the map element is set before the library starts. The element comes before the scripts in every page.
{
  const map = document.getElementById("map");
  map.style.width = `${window.pageParams.w}px`;
  map.style.height = `${window.pageParams.h}px`;
}
