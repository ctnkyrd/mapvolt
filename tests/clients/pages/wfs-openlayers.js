// OpenLayers with a VectorSource that reads GeoJSON from /wfs. Page address: server, layer (parcels, roads or stops),
// mode and the view (x, y, z, w, h of params.js).
//   mode=pages  strategy "all": the loader reads page after page, as long as the answer has a "next" link
//   mode=bbox   strategy "bbox": the loader asks for the box of the view, and reads its pages
//   mode=url    the simplest source there is: `url` and `format`, no paging; a layer of more than one page must fail
// The page keeps what it saw in window.wfsPage, for the test to read. It decides nothing itself.
(() => {
  const q = new URLSearchParams(location.search);
  const { server, x, y, z } = window.pageParams;
  const layer = q.get("layer") ?? "stops";
  const mode = q.get("mode") ?? "pages";
  const count = q.get("count") ?? "25";
  const key = layer === "stops" ? "stop_code" : "id";
  const format = new ol.format.GeoJSON();
  const log = { mode, layer, key, requests: [], pages: [], received: [], extents: [], errors: [], finished: false };
  window.wfsPage = log;

  const address = (extra) =>
    `${server}/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=mapvolt:${layer}&OUTPUTFORMAT=application/geo%2Bjson${extra}`;

  // Reads the first address and every "next" link after it. A page that is not complete would stop the chain
  // without a link, so the test compares what arrived with the table.
  async function readPages(first, projection) {
    const features = [];
    for (let next = first, n = 0; next && n < 2000; n++) {
      log.requests.push(next);
      const response = await fetch(next);
      if (!response.ok) throw new Error(`${response.status} ${await response.text()}`);
      const page = await response.json();
      log.pages.push({ returned: page.features.length, numberReturned: page.numberReturned });
      for (const f of page.features) log.received.push(String(f.properties[key]));
      features.push(...format.readFeatures(page, { featureProjection: projection }));
      next = (page.links ?? []).find((l) => l.rel === "next")?.href;
    }
    return features;
  }

  const options = { format };
  if (mode === "url") {
    options.url = address("");
  } else {
    options.strategy = mode === "bbox" ? ol.loadingstrategy.bbox : ol.loadingstrategy.all;
    // Since OpenLayers 10.11.0 (not in 10.8.0) a loader that returns a promise is the normal form: the source adds the
    // features that the promise gives, fires featuresloadend itself, and fires featuresloaderror when the promise fails.
    // The success and failure arguments are then switched off (source/Vector.js, loadFeatures: `disableCallbacks =
    // true`), so a loader that adds the features and calls success() itself gets an error: addFeatures(undefined) throws.
    options.loader = async (extent, resolution, projection) => {
      log.extents.push(extent);
      const box = mode === "bbox" ? `&BBOX=${extent.join(",")},EPSG:3857` : "";
      try {
        return await readPages(address(`&COUNT=${count}${box}`), projection);
      } catch (error) {
        log.errors.push(String(error));
        throw error; // the source fires featuresloaderror
      }
    };
  }
  const source = new ol.source.Vector(options);
  source.on("featuresloadend", () => (log.finished = true));
  source.on("featuresloaderror", () => {
    log.errors.push("featuresloaderror");
    log.finished = true;
  });
  new ol.Map({
    target: "map",
    layers: [new ol.layer.Vector({ source })],
    view: new ol.View({ center: [x, y], resolution: 156543.03392804097 / 2 ** z }),
    controls: [],
  });
  window.wfsSource = source;
  // What is in the source, by the key column, and its extent in EPSG:3857.
  window.wfsResult = () => ({
    keys: source.getFeatures().map((f) => String(f.get(key))),
    types: [...new Set(source.getFeatures().map((f) => f.getGeometry().getType()))],
    extent: source.getExtent(),
  });
})();
