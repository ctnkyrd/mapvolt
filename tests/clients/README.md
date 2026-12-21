# Client tests

Our own tests check the standard as we read it. These tests check the programs that people use: real map
clients ask a Mapvolt server for maps, and the test looks at what comes back and at what the client does with it.

Everything here is a test tool. It has its own pinned versions and lock files and never reaches the product.

## What is tested

| Layer | What | Clients | Needs |
|---|---|---|---|
| 1. Recorded requests | The requests that each client sends with default settings are replayed against the server. Status, content type, picture size or error code, and the CORS header are checked | Leaflet, OpenLayers, MapLibre GL JS, OWSLib, GDAL and QGIS, all recorded from the real programs | Node only |
| 2. Real clients in a browser | The page loads the library from `node_modules`, with no outside server or tile source. Playwright reads the screen | Leaflet, OpenLayers (`TileWMS` and `ImageWMS`), MapLibre GL JS, in headless Chromium | Node, Playwright, Chromium |
| 2. Real client without a browser | Capabilities, layers, styles, CRS and boxes, a map fetched by the values found there, the error text | OWSLib, on a server with layers and on one without | Python |
| 2. Real clients in a container | The layer is opened, a picture is written and known pixels are compared; what the client shows for an error | GDAL (WMS driver), QGIS (PyQGIS without a screen) | Docker |
| 2. WFS clients | Every key of a layer arrives once over several pages (30 features a page), counted against PostgreSQL. CORS on every page | OpenLayers (GeoJSON, `VectorSource`, headless Chromium), OWSLib (`WebFeatureService` 2.0.0, both formats), GDAL (`ogr2ogr` to GeoPackage) | Node, Playwright, Python, Docker |
| 3. Test suite | The CITE suite for WMS 1.3.0 in TEAM Engine, run against the seed tables. Failed tests are listed and judged by a person | `ets-wms13` | Docker |

The Mapvolt server is started by the tests, from the source tree or from a built `mapvolt.dll`, on a free port,
with `server.cors` set to the address of the test page. It only reads from the database.

### Versions

| Client | Version | Where it is pinned |
|---|---|---|
| Leaflet | 1.9.4 | `package.json`, `package-lock.json` |
| OpenLayers (`ol`) | 10.11.0 | same |
| MapLibre GL JS | 6.22.0 | same |
| Playwright | 1.66.0, Chromium headless shell | same |
| OWSLib | 0.36.0 and its dependencies | `requirements.txt` |
| GDAL | 3.14.0 development build, image pinned by digest | `docker/gdal.mjs`, `docker/gdal-wfs.mjs` |
| QGIS | 3.44.16 (the `ltr` image), pinned by digest, x86-64 only | `docker/qgis.mjs` |
| OGC test suite for WMS 1.3.0 | `ets-wms13` 1.34, pinned by digest, x86-64 only | `docker/ogc.mjs` |

### What the browser tests check

- **The layer appears, at the right place, north up** (`pixels.spec.mjs`). The table `compass` of `tests/database/seed.sql`
  has two rectangles that are not alike. The test computes by hand, from their coordinates, where they must lie
  on the screen. The fill colour must be exactly right a few pixels inside each shape and the background a few
  pixels outside. Size and position are measured from the amount of colour along the middle row and column.
  Done at two zoom levels (18 and 16), with WMS 1.3.0 and 1.1.1, and on a screen of pixel ratio 2.
- **No visible line where tiles meet** (`seams.spec.mjs`). The client draws parcels (polygons), roads (lines with
  casing) and stops (point symbols) as tiles. One `GetMap` of the whole area is the reference. The numbers (largest
  difference, mean, pixels above 2 and above 16 of 255, share at a tile edge) are written to the output.
- **Moving the view while requests run** (`panning.spec.mjs`). Every map request is delayed by 300 ms, the view moves
  several times and zooms out and in. The end picture must be identical to a clean load, no request may fail except
  by a cancel of the client, and the server must still answer.
- **Errors** (`errors.spec.mjs`). A client notices an unknown layer, the page stays blank, and the test says
  whether the text of the server reaches the user. Leaflet with default options asks for JPEG and gets the
  `InvalidFormat` answer that names the cure.
- **CORS** (`cors.spec.mjs`). With the origin from `server.cors` every client draws, and a page can read the
  headers that the server exposes. With another origin, clients that fetch the picture (MapLibre) or read its pixels
  (`crossOrigin`) fail. Plain image tags do not need CORS to draw, so Leaflet and OpenLayers with default settings
  still draw.
- **OpenLayers reads our Capabilities** with its own parser (`capabilities.spec.mjs`).

### What the OWSLib tests check

`python/test_owslib.py`: reads the Capabilities of a configured server and of an empty one, lists layers, styles,
CRS and boxes, fetches a map with the layer, style, CRS and box found in the Capabilities and checks the pixels,
and reads the text of an error. OWSLib asks for version 1.1.1 when no version is given, and the server answers
Capabilities of the version asked for (root element `WMT_MS_Capabilities` for 1.1.1, `WMS_Capabilities` for 1.3.0),
so both the default and `version="1.3.0"` work. The replay of layer 1 checks the root element by version.

### What the WFS tests check

They use `documents/wfs.yaml`: the tables `cadastre.parcels` (676 polygons), `osm.roads` (40 lines) and `transit.stops`
(80 points, text key), and `limits.page_features: 30`, so every layer comes in several pages. What a layer must hold
(keys, counts in a box, extents) is asked from PostgreSQL by `scripts/postgres.mjs`, which runs `psql` inside the
container `mapvolt-testdb` (`MAPVOLT_TEST_DB_CONTAINER` names another). The server is never asked what it should return.

- **GDAL** (`docker/gdal-wfs.mjs`, in a container): `ogr2ogr` from `WFS:` to GeoPackage for each layer. Every key once
  (a repeated row is seen, since the keys are listed and not only counted), the pages that GDAL asked for, the plain
  geometry type without `-nlt` (`Point`, `Polygon`, `LineString`), `-spat` (GDAL 3.14 sends the box inside `FILTER`)
  against `ST_Intersects`, and `-t_srs EPSG:4326` against the extent that PostGIS computes.
- **OpenLayers** (`tests/wfs.spec.mjs`, page `pages/wfs-openlayers.html`): the page comes from another origin than the
  server. A `VectorSource` with a loader that follows the `next` link reads all parcels, with the `bbox` strategy it
  reads the stops in the box of the view, a page of another origin reads nothing, and a plain `url` source on a layer
  of several pages fails with the text of the server and not with a short map. The keys are counted on what the loader
  received, because OpenLayers does not add a feature with an id it already has and so hides a repeated row.
- **OWSLib** (`python/test_owslib_wfs.py`): contents, `get_schema`, every page in GeoJSON and in GML, `bbox=`, and the
  text of the server for a bad filter. OWSLib 0.36.0 sends `filter=` over GET as `QUERY`, which WFS 2.0.0 does not
  have, so every `filter=` of OWSLib is refused with a text that says to send `FILTER`; the second test sends a bad
  `FILTER` by hand. OWSLib calls a polygon layer "3D Polygon" and does not know the geometry of a line layer
  (`gml:CurvePropertyType`).

**QGIS** (`docker/qgis-wfs.mjs`, `docker/qgis_wfs.py`, by hand only, x86-64 image, never pulled by the script). The test
makes the schema `mapvolt_qgis` in the test database and drops it again.

- 50,000 points are read in 5 pages of 10,000 (QGIS asks once more after the last full page and gets an empty one), every
  key once. Then a categorized style with one category off: QGIS 3.44 does not send the filter of a style by itself
  (QGIS 4 does), so the test sets `renderer.filter()` as the filter of the layer, as QGIS writes it, and compares the rows
  with what PostgreSQL counts for the same categories.
- A table with `interval`, `bytea`, `numeric`, `name` and a column called `1 bad name` keeps its six fields. QGIS shows the
  last one as `_x0031__x0020_bad_x0020_name`, the name that the schema has.
- With the database away (a server whose source is a closed port) the layer is invalid and `layer.error()` is empty. Our
  text is only in the Log Messages panel, under the tag WFS.

### What the seam tests expect

`seams.spec.mjs` asserts the target of the specification: a picture and the tiles of the same area differ by at
most 2 of 255 in any pixel. With all clients and all three layers the largest difference is 0 **[measured]**. The
server draws in cells of 256 px on a grid that starts at the origin of the CRS, so this holds for every picture on
the same pixel grid. A picture whose corner lies at a fraction of a pixel shows every shape at a slightly different
place and is not compared. A second test in the same file, "no strong line at the tile edges", looks at the edges
only.

## How to run

You need Node 20 or later (tested with 26), the .NET SDK of `global.json`, and a database made from
`tests/database/seed.sql`. Python is needed for OWSLib only.

```
cd tests/clients
npm ci
npx playwright install chromium
python3 -m venv .venv
.venv/bin/pip install --index-url https://pypi.org/simple -r requirements.txt

export MAPVOLT_TEST_DB="Host=127.0.0.1;Port=54329;Username=postgres;Database=mapvolt_test"
export CLIENTS_PYTHON=.venv/bin/python
node scripts/run.mjs                      # everything
node scripts/run.mjs --only replay        # layer 1 only, no browser and no Python
node scripts/run.mjs --only browsers      # same as: npx playwright test
node scripts/run.mjs --only owslib
```

The tests log in as `postgres` because they create and drop tables. A server that others use must not: see
[SECURITY.md](../../SECURITY.md).

Without `MAPVOLT_HOST_DLL` the server is started with `dotnet run --project src/Mapvolt.Host`. Set
`MAPVOLT_ARTIFACTS` to give it its own `--artifacts-path`, or build once and set `MAPVOLT_HOST_DLL` to the built
`mapvolt.dll`. Set `CLIENTS_NODE_MODULES` if the packages are installed elsewhere.

### Clients and suites in containers

These need Docker. The images are large and are pulled by the script when they are missing, but only if at least
10 GB are free in the Docker disk. They are pinned by digest in the scripts. The QGIS image and the OGC suites exist
for x86-64 only, so they run emulated on an ARM machine (slow to start, but a run takes seconds to minutes).

```
node docker/gdal.mjs [--record]                   # GDAL WMS driver: Capabilities, a picture, pixels, errors
node docker/gdal-wfs.mjs                          # GDAL WFS driver: ogr2ogr of three layers to GeoPackage, -spat, -t_srs
node docker/qgis-wfs.mjs                          # QGIS as a WFS client: 50,000 points, a filter, odd columns, a database that is away
node docker/qgis.mjs [--record]                   # QGIS through PyQGIS without a screen: the same, and its message log
node docker/ogc.mjs --suite wms13 --out <folder>  # CITE test suite, WMS 1.3.0
node docker/ogc.mjs --suite wms11 --out <folder>  # CITE test suite, WMS 1.1.1
```

`gdal-wfs.mjs` never pulls an image by itself: when the image is missing it stops and prints the `docker pull` command
(`CLIENTS_PULL=1` makes it pull the pinned digest after a check of the free space). Like the other container tests it
runs by hand, not in CI. On Linux its container shares the network of the host.

The server and a recording proxy listen on 127.0.0.1 only. Docker Desktop lets a container reach them by the name
`host.docker.internal`, and nothing else can, and they exist only while a script runs. The containers are named
`mapvolt-...` and run with `--rm`. With `--record`, the requests that GDAL or QGIS really sent (logged by the proxy)
are written to `recorded/`.

**The suites.** `ogc.mjs` writes the log of each run, and a list of the tests that failed (with the suite's message
and our answer to the first requests of the test) to the folder you name. Keep that folder out of the repository:
the results are not part of it, and Mapvolt never claims to be certified or compliant. A
failed test is judged by a person as a defect of Mapvolt, as something that this version does not do on purpose
(other CRSs, GetFeatureInfo), or as an expectation that comes from the data set of the suite (its layers `cite:...`).
The tests of the suite that need a person at the screen ("interactive") do not run in this way.

To start a server by hand, for example for QGIS on the desktop:

```
node scripts/server.mjs start --origin http://localhost:4173    # prints the address
node scripts/server.mjs stop
node scripts/server.mjs start --empty                          # a server without layers
```

### Recording again

```
node scripts/record.mjs                                          # Leaflet, OpenLayers, MapLibre GL JS
MAPVOLT_URL=<address of a server> .venv/bin/python -I python/record_owslib.py
```

A file in `recorded/` names the client, its version, whether it was recorded or rebuilt from source, and how.
`scripts/proxy.mjs` is the recording proxy that sits between a client and a server.
The expectation of each request is written in the recording script by hand, never taken from what the server
answered. After a client is updated, record again and look at the difference of the files: that difference is the
change of what the client sends.

## What is not automatic

- **QGIS on the desktop.** QGIS runs without a screen through PyQGIS. The desktop program with its panels does not.
  By hand: add the server as a WMS connection, add layers, pan and zoom, and look at the Log Messages panel after an
  error. For an unknown layer QGIS checks the names itself and shows no text of ours. For a format or style that
  the server refuses, the text appears in the Log Messages panel.
- **The interactive tests of the OGC suite** (layer order, aspect ratio, sanity checks of the CITE layers): they need
  a person and the data set of the suite.
- **ArcGIS Earth and ArcGIS Pro.** By hand, before a release. The ArcGIS Maps SDK for JavaScript is not open
  source and is not used here.
- **QGIS as a WFS client on the desktop.** `docker/qgis-wfs.mjs` runs PyQGIS without a screen. The panels, the identify tool and the attribute table are not run.
- **Other browsers.** Only Chromium. Firefox and Safari are not run.
