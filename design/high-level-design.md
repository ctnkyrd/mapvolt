# Mapvolt: high level design

13 December 2026. Design of v0.1 to v0.3. What an implementer needs beyond it is in the **[specification of v0.1](v0.1-specification.md)**. Decisions are numbered D1 to D10. Numbers marked **[measured]** come from experiments made before the product code, on one Apple M3 Pro, many of them single runs. The experiments and their reports are not part of this repository yet, so these numbers cannot be reproduced from it. Read them as input for the design, not as performance claims about Mapvolt or other products.

**How to read it.** Project words are bold where they are explained. z6, z12 and z16 are web map zoom levels: country, city, street. CRS means coordinate reference system. SSIM measures how similar two pictures are; 1 is identical. Evidence marks: **[measured]**, **[computed]** from measured values, **[estimate]**, **[target]**, **[source]** with a link.

**All measurements come from one Apple M3 Pro laptop (arm64). Read them as ratios, never as the capacity of a server.**

## 1. One page for a busy reader

**What it is.** Mapvolt is an open source (Apache 2.0) map server in .NET 10, developed in Turkey. It reads PostGIS and later raster files, and answers standard map and feature requests (WMS, WFS, then tiles). Goals: one command to install, fast without tuning, predictable under load, configuration treated like code: planned, versioned, reversible.

> **Decided on 13 December 2026**
>
> 1. The repository is public from the first commit, with CI on GitHub runners.
> 2. v0.1 is the small version: Skia draws everything, the own filler and line overviews follow right after.
> 3. There is no outside user yet. Open data stands in for a customer's tables.
> 4. The product is called Mapvolt.
> 5. There is no x86-64 machine for load tests yet. Until then we make no statement about capacity.

**Five decisions that shape it**

1. **Drawing is the bottleneck, so drawing decides the architecture.** On real multi-layer maps 64 to 77% of the time goes into drawing and 6 to 19% into the database **[measured]**. Everything that burns CPU for a map runs inside a fixed number of **CPU slots** (permits, one per core). Waiting for the database never occupies a slot.
2. **No object per feature, no order from the database.** PostGIS only selects. Geometry arrives as compact binary and is decoded into flat pooled arrays. Each layer is sorted in our server and drawn after its last row.
3. **No request runs an unbounded query.** Before reading, the server adds up how many features a map touches, over all its layers. Above the **row budget** of 250,000 it uses **overviews** where they are fine enough: prepared grids, 8 to 17% of the table's size, that store per cell how much of the ground the features cover. The rest is drawn live in the **heavy class**: expensive requests that share at most half of the slots. At 2 million rows, or when the waiting rows fill 128 MB, a map stops with an explanation.
4. **Configuration is an immutable snapshot.** A **revision** is one numbered version of the whole configuration document. Compiled and checked, it becomes a **snapshot**: a read-only object graph in memory. Each request uses exactly one snapshot. Going back means activating an older revision.
5. **Every change is measured.** Reference images, allocated memory and an A/B speed comparison are checked on each pull request, time budgets every night. One person cannot judge agent-written code by eye.

**What v0.1 does** (the small version)

- WMS 1.3.0 with PNG maps and WFS 2.0 read with GML 3.2 and GeoJSON, from PostGIS, in any CRS that PROJ knows, including TUREF and ED50.
- Points, lines and polygons, styled by attribute and scale.
- `init` drafts a configuration from a database; `plan`, `apply` and `rollback` on one node.
- Overviews for polygon layers, so "zoom to layer" works with 10 million parcels. Lines are drawn live, up to about 1 million roads per map.
- Predictable refusal under overload, cancellation down to the database, stage timings on every response.

**What v0.1 does not do:** labels, legend, GetFeatureInfo, tiles, cache, cluster, raster. It is released as a technical preview. Admin UI and MCP are outside this design; section 2 shows where they would attach. Access keys per layer and client came after the design: the specification (sections 1.2 and 1.4) describes them.

## 2. System context and modules

```mermaid
flowchart LR
  Q[QGIS] --> S
  W[Web maps:<br/>OpenLayers, Leaflet] --> S
  O[Scripts and ETL] --> S
  A[Operator:<br/>plan, apply, rollback] --> S
  S[Mapvolt<br/>one process per node]
  S -- "reads only" --> D[(Data PostGIS,<br/>owned by the user)]
  S -- "revisions, jobs, overviews<br/>from v0.2" --> C[(Control PostgreSQL)]
  S -. "v0.3" .-> F[COG files, GeoPackage]
```

The server knows two PostgreSQL roles. The **data database** belongs to the user and is only read. The **control database** belongs to the server and exists only in a cluster. One PostgreSQL instance may play both.

One process, one binary.

```mermaid
flowchart TD
  HOST[Host<br/>Kestrel, wiring, CLI] --> PW[Protocols.Wms]
  HOST --> PF[Protocols.Wfs]
  HOST --> CFG[Config]
  HOST --> SPG[Sources.PostGis]
  HOST --> PRJ[Projection]
  HOST --> REN[Render]
  HOST --> OV[Overviews]
  PW --> ENG[Engine<br/>plan, slots, deadlines, pipeline]
  PF --> ENG
  ENG --> CORE
  CFG --> CORE
  SPG --> CORE
  PRJ --> CORE
  REN --> CORE
  OV --> CORE
  CORE[Core<br/>contracts, plain data,<br/>exact-area arithmetic]
```

| Module | Does | May use | Must not use |
|---|---|---|---|
| Core | Interfaces, geometry batches, snapshot types, error types, the area-per-pixel arithmetic shared by overview builder and filler | .NET base library | everything else |
| Engine | Plans a request, guards slots, memory and deadlines, runs the pipeline | Core | Npgsql, Skia, PROJ, ASP.NET |
| Sources.PostGis | SQL text, batches, TWKB and WKB decoding, table facts | Core, Npgsql | Skia, NetTopologySuite |
| Projection | PROJ calls and their fast approximation | Core, PROJ | |
| Render | Points, lines and polygons through Skia, PNG writer, later the own filler | Core, Skia | Npgsql |
| Overviews | Builds, stores and serves overviews | Core | Npgsql (it reads through the source contract) |
| Config | Document, validation, style compilation, revisions, snapshot build | Core, YamlDotNet | |
| Protocols.* | Parse parameters, write XML, map errors | Core, Engine, ASP.NET | SQL, Skia |
| Host | Wiring, command line, admin socket, health, metrics | all | |

An architecture test enforces this table; a forbidden reference breaks the build. `System.IO.Hashing` from the .NET team (hashes, checksums) counts as part of the base library.

**Module boundaries cost nothing** because a batch of up to 1,024 features crosses them, never a single feature. Into native code goes a whole ring, never one vertex.

**The contracts** with all fields, who returns which buffer and what runs on which thread are in [section 3 of the specification](v0.1-specification.md#3-contracts-of-core). Extension is by source code, not by runtime plugin.

**Where the excluded parts would attach:** the admin UI and MCP on top of the same plan and apply operations the command line uses. Access keys attached as planned: a step in the Host finds the client, and the protocols turn a name into a layer only with its right, so the Engine sees allowed layers only.

## 3. Basic GIS server functions

### WMS 1.3.0: maps

| Operation | Parameters | Limits | Version |
|---|---|---|---|
| GetCapabilities | `SERVICE`, `REQUEST`, `VERSION` | Precomputed per snapshot; lists every active layer, with `queryable="0"` until GetFeatureInfo exists | v0.1 |
| GetMap | `LAYERS`, `STYLES`, `CRS`, `BBOX`, `WIDTH`, `HEIGHT`, `FORMAT`, `TRANSPARENT`, `BGCOLOR`, `EXCEPTIONS` | 4096 x 4096 px or less (section 6), 50 layers; both announced in Capabilities. PNG only. `EXCEPTIONS=INIMAGE` and `BLANK` are answered as XML | v0.1 |
| GetFeatureInfo | `QUERY_LAYERS`, `INFO_FORMAT`, `I`, `J`, `FEATURE_COUNT` | 50 features per layer | v0.2 |
| GetLegendGraphic | `LAYER`, `STYLE`, `FORMAT` | | v0.2 |

- **GetMap without `VERSION` is refused,** because a guess can swap the axes without an error. How parameters are read and which codes are used: [section 13 of the specification](v0.1-specification.md#13-requests-and-errors).
- **WMS 1.1.1 is served beside 1.3.0,** GetCapabilities and GetMap. OWSLib and GDAL ask for 1.1.1 Capabilities first, and Leaflet sends 1.1.1 maps by default ([source](https://github.com/Leaflet/Leaflet/blob/v1.9.4/src/layer/tile/TileLayer.WMS.js#L54)), with `SRS` instead of `CRS` and always x before y.
- **Axis order depends on protocol, version and CRS.** In WMS 1.3.0 TUREF/TM30 is north first and ED50/UTM 36N east first; in 1.1.1 everything is east first. Rules, published CRSs and `CRS:84`: [section 5 of the specification](v0.1-specification.md#5-coordinate-systems).
- **Behind a proxy** the public address must be configured, because QGIS sends its GetMap requests to the URL in Capabilities. Browsers need CORS. Both are part of v0.1 ([section 1](v0.1-specification.md#1-configuration-document)).

### WFS 2.0: features, read only

| Operation | Parameters | Limits | Version |
|---|---|---|---|
| GetCapabilities, DescribeFeatureType | as in the standard | Schema generated from the table | v0.1 |
| ListStoredQueries, DescribeStoredQueries | | Only `GetFeatureById` | v0.1 |
| GetFeature by stored query | `STOREDQUERY_ID`, `ID` | One feature | v0.1 |
| GetFeature with `BBOX` or `FILTER` | `TYPENAMES`, `COUNT`, `STARTINDEX`, `SRSNAME`, `PROPERTYNAME`, comparison and BBOX filters | Page of 10,000 features, never shorter except the last | v0.1 |
| GetFeature with `RESULTTYPE=hits` | same filters | Exact count, heavy class, inside the deadline | v0.1 |
| GetPropertyValue, more filters | | | v0.2 |
| Transactions | | Not planned, read only | none |

v0.1 claims the conformance class "Simple WFS". "Basic WFS" also needs GetPropertyValue ([OGC test suite](https://cite.ogc.org/te2/about/wfs/2.0.0/site/)). A table without a key is not published over WFS, because paging would repeat or skip features. Pages carry `numberMatched="unknown"`, which the schema allows ([wfs.xsd](http://schemas.opengis.net/wfs/2.0/wfs.xsd)): an exact count would cost 170 to 200 ms per page of a large layer **[measured]**.

### Later protocols

| Protocol | Operations | Version |
|---|---|---|
| WMTS 1.0.0 | GetCapabilities, GetTile (query and REST form) | v0.2 |
| Vector tiles | `/tiles/{z}/{x}/{y}`, made by `ST_AsMVT` in PostGIS | v0.2 |
| OGC API Features | Landing page, conformance, collections, items, item; `bbox`, `limit`, `crs`, property filters | v0.3 |

### Errors

A broken or missing map must never look like an empty area. QGIS leaves the layer blank, writes a line to its log panel, does not retry a failed GetMap and ignores `Retry-After`. The text of a `ServiceExceptionReport` reaches that log only when the HTTP status reports no error ([QGIS source, lines 4727 to 4812](https://github.com/qgis/QGIS/blob/11528f66c1198fa2ef4b98e297164272446d5f57/src/providers/wms/qgswmsprovider.cpp#L4727)). Leaflet ([source](https://github.com/Leaflet/Leaflet/blob/v1.9.4/src/layer/tile/TileLayer.js#L208)) and OpenLayers ([source](https://github.com/openlayers/openlayers/blob/v10.2.1/src/ol/ImageTile.js#L84)) also do not retry by themselves.

| Situation | WMS | WFS |
|---|---|---|
| Wrong parameter, unknown layer or CRS | 200, `ServiceExceptionReport` with code and a sentence that says what to change | 400, `ows:ExceptionReport` |
| Image or page too large | Same, with the limit in the text | 400, with the limit. Nothing has been sent yet |
| A live map stops at 2 million rows, 128 MB or the deadline (D2) | Same, with the rows counted, the limit and "zoom in" | Does not occur, results are paged |
| Overload, no memory left, or an overview still being built at the deadline | 503 + `Retry-After`, XML body | 503 + `Retry-After` |
| Data database down | 503, names the source, not the connection | Same |
| Internal error | 500 with a request id | Same |

Status 200 for a WMS error looks wrong, but it is the only way our text reaches a QGIS user. Such responses carry `Cache-Control: no-store` and count as errors in the metrics.

## 4. Life of a request

### GetMap

```mermaid
sequenceDiagram
  participant C as Client
  participant P as Protocols.Wms
  participant E as Engine
  participant D as PostGIS
  participant R as Work in a CPU slot
  C->>P: GetMap
  P->>E: MapRequest
  E->>E: take snapshot, set 10 s deadline,<br/>add up rows in the count grids,<br/>reserve picture memory
  alt over the row budget and overview fine enough
    E->>R: draw this layer from its overview
  else live, above the budget in the heavy class
    E->>D: one batch with all layer queries
    loop chunks of up to 1,024 rows
      D-->>E: TWKB rows in any order, counted
      E->>R: decode, project, drop needless points
      R-->>E: rows in pixels, kept in memory
    end
    Note over E,D: stops at 2 million rows, 128 MB<br/>of waiting rows or the deadline
    D-->>E: end, connection goes back to the pool
    E->>R: per layer, after its last row:<br/>sort by rule and key, draw
  end
  R->>R: write PNG
  R-->>P: bytes
  P-->>C: 200, with stage timings
  Note over C,R: A dropped connection cancels the query<br/>and stops drawing at the next chunk
```

- **One batch per database:** all layer queries go out in one `NpgsqlBatch` on one connection. With 10 ms network latency this cut p50 from 35.9 to 14.3 ms **[measured]**.
- **Reading and decoding overlap.** The job holds a slot only while a chunk is waiting, and a busy CPU does not hold connections while memory lasts (section 6).
- **Count grid:** a small table of feature counts per 2.4 km square and style class, about 1 MB per class, written by the overview builder. It decided 6 of 6,000 test views wrongly, the PostgreSQL planner 90, and with a filter the planner was wrong in 42% of the views near the limit **[measured]**. Where no grid exists, the planner only chooses the class of the request.
- **Our server sorts, not PostgreSQL.** Without `ORDER BY` PostgreSQL promises no order: streets would cover motorways, and two requests for one map could differ. With it, 250,000 rows take 2.4 to 5.2 times as long; our own sort by style rule and key takes 14 to 73 ms **[measured]**.
- **What this costs.** A layer is drawn only after its last row, so its rows wait in memory (section 6), and the 5 to 19% lower p50 of drawing while rows arrive **[measured]** is given up. This is accepted: `ORDER BY` loses it too, because its first row comes after 85 to 95% of the time, and one path needs only one set of reference images.

**Time budget.** Istanbul with land use, roads (two strokes) and buildings; mean ms per stage on one thread, with Skia drawing everything **[measured]**.

| Stage | z16, 256 px | z14, 256 px | z16, 1024 px | z14, 1024 px | z12, 1024 px |
|---|---|---|---|---|---|
| Features | 570 | 6,570 | 6,850 | 71,400 | 37,100 |
| Parse and plan **[estimate]** | 0.2 | 0.2 | 0.2 | 0.2 | 0.2 |
| Fetch | 0.5 | 2.7 | 3.2 | 26 | 27 |
| Decode | 0.1 | 0.6 | 0.6 | 5 | 7 |
| Draw | 2.5 | 15 | 33 | 168 | 111 |
| PNG | 0.8 | 1.3 | 13 | 18 | 11 |
| **Total, one after another** | 3.9 | 20 | 50 | 217 | 156 |
| **v0.1 budget on the same machine [target]** | 5 | 24 | 60 | 260 | 190 |

The budget is the total plus 20%, which leaves room for the sort (4 to 21 ms for 71,400 rows **[computed]**). Projection adds about 0.6 ms per 170,000 vertices **[measured]**.

### GetFeature

```mermaid
sequenceDiagram
  participant C as Client
  participant P as Protocols.Wfs
  participant E as Engine
  participant D as PostGIS
  C->>P: GetFeature, count = 10,000
  P->>E: FeatureRequest with filter
  E->>E: take snapshot, set deadline
  E->>D: one query, ordered by key, limit count + 1
  loop chunks, each inside a CPU slot
    D-->>E: rows as WKB
    E->>P: decode, exact PROJ, GML or GeoJSON
    P->>P: append to the page store<br/>(16 MB in memory, the rest in a file)
  end
  E-->>D: connection back to the pool
  Note over P: numberReturned and the<br/>"next" link are now known,<br/>every possible error has happened
  P-->>C: head, page, end (no slot, no connection)
```

**The whole page is ready before the first byte is sent.** `numberReturned` stands in the first element, a slow client must not hold a connection, and an error in the middle, also in a projection, must not become a cut-off document with status 200.

**A page is never shorter than requested.** QGIS pages with `STARTINDEX`, ignores `next`, and takes a short page as the last one ([source](https://github.com/qgis/QGIS/blob/11528f66c1198fa2ef4b98e297164272446d5f57/src/providers/wfs/qgswfsfeaturedownloaderimpl.cpp#L946)). Large pages go to a file, and beyond 512 MB the request is refused.

| Page of 10,000 buildings, 7 points on average | Time |
|---|---|
| Fetch and write GML 3.2 | 5.8 ms **[measured]** |
| Fetch and write GeoJSON | 6.1 ms **[measured]**; PostGIS's own function needs 10.4 ms |
| Exact projection of about 70,000 vertices | about 11 ms at 158 ns each **[computed]** |
| Finding the page by key, any depth | 0.3 to 1.0 ms per 1,000 rows **[measured]** |
| Finding the page by `OFFSET` 1 million | 370 ms **[measured]** |

`next` links therefore carry the last key. For clients that count, the server remembers which key ended each page; only a jump uses `OFFSET`. Types, identifiers and limits are in [section 10 of the specification](v0.1-specification.md#10-wfs). WFS reads WKB, not TWKB, because TWKB rounds coordinates and fails on curves.

## 5. Data, projection, drawing, overviews, raster

### What is built and what is taken

| Part | Ours or library | Why |
|---|---|---|
| PostgreSQL protocol | Npgsql | Mature, supports batches |
| Geometry decoder | Ours | NetTopologySuite allocates about 15 times more **[measured]** |
| Projection mathematics | PROJ, packaged without GDAL | A wrong coordinate is a silent error |
| Projection speed | Ours: 17 x 17 grid | 170,000 vertices in 0.6 instead of 26 ms **[measured]** |
| Fill without outline | Skia in v0.1, ours from package 12 | Skia leaves seams between neighbours, or tears holes where they overlap (D9) |
| Points, lines, outlined polygons, later text | Skia, called directly | Works today; a stroker of our own is decided in v0.2 |
| Overviews | Ours | No library offers them |
| PNG | Ours | 2.0 to 2.5 times faster than Skia's at equal content, 16 to 23% larger **[measured]** |
| GML, GeoJSON | Ours | Faster than PostGIS's functions, and GeoJSON is identical on 116,199 features **[measured]** |
| Raster decoding | GDAL, as block reader | Format variety |
| Raster warp (resampling into the map's CRS) | Ours | 4 to 29 times faster than GDAL's best variant **[measured]** |
| Vector tiles | `ST_AsMVT` | Nothing to gain in the server |

The comparisons are between our prototypes and the libraries named, on one machine and few data sets, with settings we chose. They say nothing about those libraries in general.

### Reading PostGIS

```sql
SELECT ST_AsTWKB(geom, @digits), rule, id FROM parcels
WHERE geom && @box          -- simplified; rule comes from the style, no ORDER BY
```

- **TWKB** is PostGIS's compact geometry format with rounded coordinates. `@digits` keeps the rounding below 0.05 px. It is 4.1 to 6.7 times smaller than standard WKB. It costs PostgreSQL up to 27% more CPU at 8 connections, yet cuts p50 by 43 to 70% on a 1 Gbit/s network **[measured]**.
- **The box is wider than the picture:** by half the widest line or symbol, reprojected with extra points along its edges ([section 6 of the specification](v0.1-specification.md#6-query-box-and-margins)).
- **Unusual geometry** (SRID 0, `geography`, Z and M, mixed types, curves, NULL, NaN) has one rule each for map, WFS and overview ([section 4](v0.1-specification.md#4-geometry-cases)).
- **Our connections set `random_page_cost = 1.1`.** With PostgreSQL's default of 4, meant for spinning disks, the planner leaves the spatial index between 300,000 and 400,000 rows and reads the whole table: 1,164 instead of 198 ms **[measured, table in memory]**.
- **Nothing is simplified in SQL.** It costs 43 to 170% more PostgreSQL CPU and opens holes between neighbouring parcels **[measured]**.

> **D8. Row order on disk: advise only.** `plan` reads sample boxes, warns if they touch more than 3 times the pages of a sorted table **[estimate]**, and prints the command that sorts it.
>
> **Against it:** this is the largest single lever found, 15 times fewer pages and cold reads of 30 instead of 643 ms **[measured]**.
>
> **Why still:** the server never writes to the user's database, and a copy of our own would have to follow every edit.
>
> **Reversed by:** first users who cannot sort their tables and see cold reads above 0.5 s.

### Projection

- PROJ computes exactly. For maps it is called only on 17 x 17 points across the picture; everything between is interpolated.
- The grid is accepted if the error at its test points is at most 0.05 px; otherwise it is made denser, and only then full PROJ is used.
- EPSG:4326 to 3857 uses the closed formula (9.7 instead of 64 ns per vertex **[measured]**).
- A grid point without a valid result clips the request to the CRS's area of use. WFS always uses full PROJ. Each slot has its own PROJ context, because PROJ objects belong to one thread.

### Drawing

| Shape | v0.1 | From package 12 |
|---|---|---|
| Point symbol, line, text (v0.2) | Skia | Skia |
| Polygon with outline, one path each | Skia | Skia |
| Polygon without outline, no overlaps in the layer | Skia, adding up in an empty layer | **Filler** (ours) |
| Polygon without outline, overlapping | Skia, one path each; seams stay | **Filler** |
| Polygon below 1.5 px in both directions | as above | **Stamp** (ours) |

Filler and stamp write into a **coverage buffer**: four 16 bit numbers per pixel, the colour and how much of the pixel is already covered.

**What Skia cannot do.** If two neighbouring parcels each cover half a pixel, drawing them one after the other gives 75% ink, not 100%. A light line appears along every shared boundary; at z13 31% of the covered pixels are too light **[measured]**. The filler computes the exact area per pixel. What still fits is added, so neighbours close to 100%; what no longer fits covers what was there, so overlaps come out right too. Skia can do the first half at no extra time: adding up in an empty layer leaves 1.6% light pixels at z13, but tears holes where polygons overlap **[measured]**.

| 1024 px, fill only **[measured]** | Skia, one path each | Own filler, bounds-checked |
|---|---|---|
| Parcels z14, 56,000 | 64 ms | 24 ms |
| Parcels z12, 361,000 | 178 ms | 61 ms |
| Buildings z14 | 39 ms | 12 ms |
| Land use z12, overlapping, large polygons | 24 ms | 10 ms |
| Pixels that are too light, parcels z13 | 31% | 1.2% (first, unpublished prototype) |

The stamp adds the real area of a tiny shape to the pixels its box touches; the Skia column already has a simple one. Points are dropped only if the outline moves by less than 0.25 px; at 0.5 px holes appear between parcels **[measured]**.

> **D9. Our own filler for fills without outline; Skia for everything else.** It comes with package 12, the first one after v0.1. Colours with their own transparency stay with Skia. The bounds-checked version beat Skia on all 13 views, by 5% to 3.5 times, and 5.2 million random polygons, also invalid ones, caused no exception and no write outside their box **[measured, arm64]**. **Gate:** by the A/B rule of section 9 no view is more than 5% slower than Skia on either CI architecture, and the mean error against the exact picture is at most 4 of 255 down to z13 and never above Skia's. Passed on arm64, open on x86-64.
>
> **Against it:** it is much geometry code for one reviewer, and fuzzing found two overflows in it. A polygon that fills the whole picture costs 0.1 ms more than with Skia.
>
> **Fallback:** what v0.1 does (table above).
>
> **Reversed by:** the gate on x86-64.

> **D3. Neighbouring polygons are never joined into one path.** Joining costs 40 to 90% more fill time, and with five mixed styles 26% of the pixels stay too light **[measured]**.
>
> **Against it:** joining needs no new geometry code.
>
> **Reversed by:** the filler failing its gate.

**Lines are the largest remaining cost.** Two safe settings cut road layers from 85 to 41 ms at z12 and from 68 to 38 ms at z14, at SSIM .96 to today's picture **[measured]**: points that move a line by less than 0.25 px are dropped, and lines thinner than 3 px get simple corners and ends.

**The stroke engine is replaceable,** and the choice falls in v0.2. Blend2D drew fill plus line 2.1 to 2.8 times faster than Skia **[measured, from C++]**; an unpublished prototype of our own stroker needed half the time of the safe settings.

| Cost of a later switch | What keeps it small |
|---|---|
| Exact reference images with strokes must be recorded and looked at again. Fills are ours from package 12 and do not change | A second, engine-independent check compares with the truly covered area, so only differences above a threshold need eyes |
| The outline part of the stamp is calibrated to Skia's light hairline | Calibration is a small table measured by a test and owned by the stroke engine |
| About 20 native functions to bind, and packages per platform **[estimate]** | `ILayerPainter` takes flat arrays and a compiled style and writes into memory that we own. No Skia type crosses it |

### Overviews

An overview stores values per cell and **style class**: the features for which the same conditions of the style are true. Coarser levels are made by adding four cells into one. Colours are applied when drawing, so a colour change needs no rebuild; a changed condition does ([list](v0.1-specification.md#22-style-class)). **All grids lie in EPSG:3857**, with the levels of web maps. A table in another CRS is projected while building, through 17 x 17 points per region, which costs nothing measurable (3.8 against 3.7 s). A map in TUREF is warped when the overview is read, which doubles the resampling, more than half of the reading time **[measured in EPSG:2154, not TUREF]**.

| Geometry | Stored per cell and style class | Drawn as | SSIM: overview | SSIM: live with Skia | Version |
|---|---|---|---|---|---|
| Polygons, fill only (parcels, cells of 0.83 px) | Covered area | Colours mixed by area | .95 to .97 | .57 to .69 one path each; .97 added up, z13 | v0.1 |
| The same with outlines, 0.83 px | And outline length | Same | .87 to .91 | .93 to .96 | v0.1 |
| The same with outlines, 0.5 px | | | .93 to .94 | .92 to .94 | v0.1 |
| Polygons that overlap (land use, z10) | The area that stays *visible*, in drawing order | Same | .999 | .967 | v0.1 |
| Lines (all roads, z10) | Length | Length x line width x 1.15, at most full | .953 | .928 | package 13 |
| Points in one colour | Count | Symbol once per occupied cell | .990 | .991 | v0.2 |
| Points with classes or outlines | Nothing | `plan` proposes a scale limit | .353 | .927 | none |

All **[measured]**. With outlines and cells near 0.83 px the overview is softer than live drawing, but at normal size hard to tell apart.

The builder books each shape **into the cells it really covers**; booking everything at the centre of its box gave salt and pepper (SSIM .10 to .46).

The builder reads every polygon table once, small ones too, because only it can tell whether polygons overlap: more than 1% of the cells end up above 100% **[estimate]**. Then a second pass in drawing order stores the visible share. For 180,000 large land use polygons it took 4.1 s **[measured]**.

> **D4. Overviews for polygons and lines; points later.** Polygons in v0.1, lines with package 13.
>
> **Against it:** lines were tested in one region only.
>
> **Until lines follow:** a layer of 2.7 million roads is refused on the first "zoom to layer", with a text that names the limit. `plan` proposes a scale range for every line and point table above the budget.
>
> **Reversed by:** line overviews below SSIM .93 in a second region or with dashed lines.

**When used.** Cells must be at most 0.83 px in the requested map, with or without outlines. Up to half a pixel the fill matches the reference, above that it is slightly soft.

```mermaid
flowchart TD
  R[Map request] --> E{"Live layers together within<br/>the row budget of 250,000?"}
  E -- yes --> L[Draw them live]
  E -- no --> F{"Another layer with a<br/>fine enough overview?"}
  F -- "yes, take the largest" --> B{Overview ready?}
  B -- yes --> O[Draw this layer<br/>from its overview]
  O --> E
  B -- "being built" --> WT[Wait inside the deadline]
  WT -- ready --> O
  WT -- "too late" --> S5[503 with Retry-After]
  F -- no --> G{"Count grids say<br/>above 2 million?"}
  G -- yes --> X[Exception with count,<br/>limit and way out]
  G -- "no, or no grid" --> H[Draw live, heavy class,<br/>count while reading]
  H -- "2 million rows, 128 MB of<br/>waiting rows or deadline" --> X
```

**Both limits, 250,000 and 2 million rows, count for the whole map, not per layer.** Each response names its path (`live` or `overview`) in a header. Every polygon table with more rows than the budget gets an overview; large line and point tables get the count grid.

| 10.4 million parcels, finest level | Size, one class | Size, five classes | Build, four connections |
|---|---|---|---|
| z11 | 33 MB, 1% of table and index | 76 MB, 2% | 2.7 s |
| z12 | 105 MB, 3% | 226 MB, 6% | 4.9 s |
| **z13 (chosen by the rule)** | 307 MB, 8% | 625 MB, 17% | 7.2 s; 11.4 s if the table is in import order |
| z14 | 836 MB, 23% | 1,620 MB, 44% | 15.8 s |

All **[measured]**. Reading a 1024 px map takes 6 to 14 ms with one class and 30 to 41 ms with five (p95 up to 56 ms).

> **D10. Row budget 250,000 per map; the finest level follows the densest place.** It is the coarsest level at which the densest window of 2560 x 1440 px, at the scale where live drawing takes over, holds at most 600,000 rows. Size is a result, not a limit: `plan` prints it, warns above 25% of the table, and `overview: { finest: 12 }` overrides the rule.
>
> **Against it:** the rule sizes one layer. Two such layers in one map take about twice as long **[computed]**.
>
> **Reversed by:** x86-64 or tables that are not in memory taking more than twice as long per row. Then the 600,000 is lowered.

Between overview and budget the map is drawn live. The worst case, parcels near Lille:

| Picture | Rows | v0.1, Skia alone: filled, outlined **[computed]** | With stamp and filler **[measured]** |
|---|---|---|---|
| 1024 px | 295,519 | 0.4 s, 0.8 s | 0.14 s, 0.46 s |
| 2560 x 1440 px | 503,091 | 0.7 s, 1.4 s | 0.27 s, 0.95 s |

One map at a time, without sort and PNG (together 0.05 to 0.2 s).

> **D1. Overviews are built before activation.** `apply` builds them and shows progress; `apply --no-wait` activates at once. The layer is always listed in Capabilities, because zoomed-in requests need no overview. A request that needs one still being built waits inside its deadline, without a slot or a connection, and then gets 503.
>
> **Against it:** activation depends on full table scans. With `--no-wait`, waiting covers tables up to 9 to 14 million rows with four connections, and about 6 to 10 million with the two of a 4-core server **[computed]**. Publishing coarse levels first needs a second pass and pays from about 30 million rows **[estimate]**: not in v0.1.
>
> **Why not 503 at once, or a partial picture:** QGIS shows 503 as a blank layer and never asks again. A script would save a partial map as a valid one.
>
> **Reversed by:** builds on server disks that take more than half the deadline for common table sizes.

> **D2. Above the budget and without a usable overview: draw live, count, stop.** The end comes at 2 million rows, 128 MB of waiting rows or the deadline. The server refuses *before* reading only when the count grid says so, never on the planner's estimate.
>
> **Against it:** a request may read for about half a second **[computed]** and then end in an exception.
>
> **Why still:** the planner estimated 117 rows for a never-analysed table of 1.17 million **[measured]**. A wrong refusal costs the map. `plan` only warns about missing statistics and computed geometry; every fresh import and every view has one of them.
>
> **Reversed by:** more than 1% of the heavy requests ending this way in the load test.

### Raster (v0.3)

- **GDAL only reads decoded blocks.** Sheet index, pool of open files, block cache, warp, painting and encoding are ours. GDAL gets one thread per call, otherwise it bypasses the slots **[measured]**.
- **Mosaics need a prepared raster overview.** A 256 px tile over 1,544 sheets took 781 ms by opening each and 0.6 ms from a prepared overview that adds 4% storage **[measured]**.
- Sheets are painted with normalised weights, otherwise light crosses appear at corners. A reduced level is used only if its size divides exactly; otherwise sheets shift by up to 0.9 px **[measured]**.
- The pool of open files has a byte limit: a handle holds 0.25 to 2.9 MB outside GDAL's cache **[measured]**.

## 6. Concurrency, overload, cancellation, memory

**Waiting and computing are separated.** Reading is asynchronous and limited by connections. Decoding, drawing and encoding run on the normal .NET ThreadPool but only while holding a CPU slot (a `SemaphoreSlim`). `ThreadPool.SetMinThreads` must be raised above the slot count, otherwise long native calls starve Kestrel.

p99 in ms of small cached answers served next to map load, 4 server cores, two repetitions, synthetic polygons **[measured]**:

| Variant | 130 maps/s | 280 maps/s (overload) | Next to 1024 px maps |
|---|---|---|---|
| Dedicated drawing threads | 16 to 24 | 17 to 18 | 6 to 15 |
| ThreadPool, default | 26 to 58 | 74 to 77 | 176 to 303 |
| **ThreadPool, MinThreads 16** | 8 to 24 | 9 | 6 |

> **D5. As many slots as the container has cores.** On 4 cores, 4 slots drew 19.1 large maps/s against 14.9 with 3, and small requests next to them had a p99 of 67 against 93 ms. With PostgreSQL on the same cores it was still 17.4 against 14.8 **[measured, real data, three runs]**.
>
> **Against it:** all runs used 4 cores of a chip with fast and slow cores.
>
> **Reversed by:** on 8 equal x86-64 cores, small requests more than 20% slower at p99 than with one slot less.

**Limits.** Every limit has a default, is visible in `plan`, and appears in the error text when it is hit.

| Limit | Default | When exceeded |
|---|---|---|
| Deadline, including all waiting | 10 s | 503; a live map above the budget: exception with its row count |
| Waiting for a slot | 2 s; heavy class: as long as the deadline leaves time for the work | 503 + `Retry-After`, at once if the expected wait is already too long |
| Heavy class: over 2 megapixels, or live above the row budget | At most half of the slots, at least one | Waits behind other heavy requests |
| Rows of a live map, all layers together | 2 million | Exception with count and limit |
| Rows waiting to be drawn, per map | 128 MB | Same |
| Connections per data database and node | 2 x cores, between 8 and 32; the overview builder has up to 4 of its own | Waits, then 503 |
| WFS page | 10,000 features by default, 512 MB | Refused before the first byte, never shortened |
| WFS filter | 1 MB of text, depth 32, 1,000 terms | 400 while parsing |
| Sending a WFS page | Outside the deadline, at least 8 KB/s | Connection closed |
| Native memory per node: pictures, buffers, rows, pages | 40% of the container limit, divided into maps 60%, WFS 20%, overview builder 20% | Request waits or ends with 503, builder slows down |
| Managed heap | 40% of the container limit | Enforced by .NET |

Except for rows and waiting rows, these are starting values **[estimate]**.

**Which limit ends a live map depends on the layer.** A waiting row needs about 70 bytes plus 8 per point that is left after thinning **[computed from the contracts; 120 bytes per parcel measured]**. Two million parcels would need 240 MB, so there the memory limit comes first:

| Layer | Per waiting row | What ends the map |
|---|---|---|
| Points | about 60 bytes | 2 million rows |
| Parcels, buildings, short roads | about 120 bytes | 128 MB, near 1 million rows |
| Long lines, 30 points left | about 310 bytes | 128 MB, near 400,000 rows |
| Detailed areas, 100 points left | about 870 bytes | 128 MB, near 150,000 rows |

The user reads, for example: "Layer parcels: 1,043,000 features read, then the memory limit of one map (128 MB) was reached. Zoom in, or ask the operator for a scale range." A drawn layer returns its memory, so the 128 MB apply to one layer after the other, the 2 million rows to the whole map. At full-screen size D10 keeps a polygon layer with an overview below both (600,000 parcels are 72 MB). A 4096 x 4096 px map of the densest place can come near the limit **[estimate]**; package 9 tests it.

- **Memory is taken in steps, never from expected rows**, because the estimate can be wrong by a factor of 10,000. A map reserves its pixels at the start (8 bytes each, 16 with the own filler) and grows by 4 MB while reading. An empty share of the server ends it with 503, because a retry can help; its own limit ends it with the sentence above. Rules and sizes: [section 8 of the specification](v0.1-specification.md#8-memory).
- **The announced picture size depends on memory:** in v0.1 4096 px from a container of 1 GiB and 3,456 px with 512 MiB **[computed]**. QGIS reads the announced size and splits larger maps ([source](https://github.com/qgis/QGIS/blob/11528f66c1198fa2ef4b98e297164272446d5f57/src/providers/wms/qgswmsprovider.cpp#L4285)).
- **Slow clients and overview builds cannot starve maps:** both have their own share, and the builder takes slots of the heavy class only when no map waits.
- **Heavy maps under load.** A heavy map takes its permit before it reads, so waiting ones hold neither a connection nor rows. A full-screen map of outlined parcels needs about 1.5 s in v0.1 **[computed]**. With 4 cores two run at once, so about 12 that arrive together finish within 10 s. With the 2 s waiting limit of small maps the fifth would be refused, and QGIS would not ask again.
- **Connections are taken in one step.** A request never asks for a second connection while holding one; that is how pools deadlock.
- **The slot belongs to the drawing job, not to the HTTP request.** If the client leaves, the job ends at the next chunk and only then frees the slot.
- **Cancellation reaches PostgreSQL** as a cancel request; the remaining time is also given to it as `statement_timeout`.
- **One thread per map in v0.1.** Splitting a map into horizontal bands brought 121 to 38 ms with 4 threads **[measured]** but left differences at band edges; it comes in v0.2.

## 7. Configuration, activation, cluster

### The document

```yaml
version: 1
sources:
  city: { type: postgis, connection: "env:CITY_DB" }   # secrets stay outside the document
layers:
  parcels:
    source: city
    table: cadastre.parcels
    styles:
      default:
        rules:                                         # the first matching rule wins
          - when: { status: disputed }
            fill: "#d05040"
          - fill: "#b08060"
            stroke: { color: "#604020", width: 1 }
```

A **digest** (a hash of the content) names every compiled part, so unchanged layers are reused and not compiled again. All keys, the complete style schema and an example with parcels, roads and points are in [sections 1 and 2 of the specification](v0.1-specification.md#1-configuration-document).

| Command | Does |
|---|---|
| `init` | Drafts a document from a database: one layer per geometry table, with title, geometry column and a default style |
| `plan` | Validates, connects, compiles, draws a test map and shows the difference to the active revision. Lists large layers with build time and size of their overviews. Warns about missing statistics, index, key and bad row order |
| `apply` | Stores a new revision if the active one is still the one you planned against, builds what is missing, activates |
| `rollback 41` | Creates a new revision with the content of 41. History only grows |
| `touch parcels` | Says that the data of a layer has changed (section 8) |
| `status` | Shows the active revision and the age of every overview |
| `doctor` | Examines a running installation; after v0.1 |

**There is no administrative endpoint on the network.** Commands reach the running server through a local Unix socket, which only the user who runs the process may open. Without a setting the server itself listens on localhost only; the container image opens all addresses.

**Nothing is published without an explicit word.** An empty server that gets a connection string (`MAPVOLT_DB`) writes a draft, shows how many tables it found and which `apply` command publishes them. `MAPVOLT_PUBLISH=all` beside it publishes at once. Without `clients` in the document, what is published is public.

A changed layer that fails to compile stops `apply`; nothing is half active.

### Activation in a cluster (v0.2)

*Whether* to switch is decided when every live node reports ready, *when* by a moment on the PostgreSQL clock, so that nodes switch together.

```mermaid
sequenceDiagram
  participant O as Operator
  participant C as Control PostgreSQL
  participant A as Node A
  participant B as Node B
  O->>C: apply: store revision 42
  C-->>A: wake-up (NOTIFY) or 2 s poll
  C-->>B: wake-up or poll
  A->>C: take overview job, build, store result
  A->>C: ready for 42
  B->>C: ready for 42
  Note over C: all live nodes<br/>are ready
  C-->>A: activate 42 at now + 3 s
  C-->>B: activate 42 at now + 3 s
  Note over A,B: each node swaps one reference.<br/>Running requests finish on 41
```

- `NOTIFY` is only a wake-up; correctness comes from polling. There is no leader: whichever node sees the last "ready" writes the activation time.
- Work that must happen once (overviews) is a row in a job table, taken with `FOR UPDATE SKIP LOCKED`. Other nodes copy the finished file through the control database.
- A node that is not ready 60 s after the last job has finished blocks the activation, and `apply` names it. `--without-node` excludes it; it must then reload before serving.

### Without PostgreSQL

| Down | Maps | Configuration | Health endpoint |
|---|---|---|---|
| Control database | Continue with the active snapshot. A restarted node starts from the last good one on disk | Changes are refused | `degraded`, still ready |
| Data database | Layers with an overview still work zoomed out; cached answers from v0.2; everything else 503 at once, no waiting for timeouts | Works, `plan` reports the source | `degraded` |

A node cut off from the control database stays on the old revision; every response carries its revision number. **Ready** means: the active revision is loaded and the port is open, also with no layers. `degraded` is still ready, so that nobody restarts a healthy server.

## 8. Cache and data change

**The cache arrives with tiles in v0.2.** Its design is fixed now, because it shapes the snapshot:

- **Memory cache per node:** encoded answers, outside the managed heap, up to the smaller of 1 GB and 10% of memory. Disk cache for tiles: v0.3.
- The **data epoch** is a number per layer that changes when the layer's data changes.
- **Key:** layer digest, data epoch, CRS, box or tile, size, format, authorisation scope.
- Version and epoch are read *before* the query starts. If they changed meanwhile, the answer is sent but not stored.
- **Coalescing:** identical requests that arrive together are drawn once. Reading continues if the first caller leaves.

In v0.1 the epoch only decides when an overview is rebuilt: one layer at a time, each at most every 10 minutes. The old one is served meanwhile.

> **D6. Changed data: PostgreSQL's counters are a hint, not a promise.**
> 1. Every 5 s, outside a transaction, one query reads for each ordinary table the three counters `n_tup_ins`, `n_tup_upd` and `n_tup_del`, the `relfilenode`, and the `oid` looked up by name. Any *different* value is a new epoch. If a counter has fallen after a broken connection, statistics were lost in a crash, and all layers of that database are rebuilt, one after another.
> 2. `touch <layer>` always works, for ETL jobs that want an immediate effect.
> 3. Where counters cannot exist (foreign tables, functions, read replicas), nothing is rebuilt by itself, because that would mean 144 full scans a day. `refresh: 6h` in the document switches it on; `plan` warns where it is missing. In v0.2 cached answers of such layers live 60 s.
>
> The documented promise is "usually 5 s, sometimes 15 s, no guarantee".
>
> **Against it:** three mechanisms to explain and test. A trigger would be exact, but we would write to the user's database.
>
> **Reversed by:** a common setup in which a change stays unseen for more than 60 s.

What the poll sees **[measured]**, mostly single trials on PostgreSQL 17:

| Case | Seen? | Consequence |
|---|---|---|
| Commit in a quiet session (QGIS edits are plain SQL) | Within milliseconds | Next poll |
| Second commit within 1 s, session stays open | After 10 s | The "sometimes 15 s" |
| Same, and the session then idles in a transaction | Not within 20 s | `touch`, or wait |
| `COPY`, refresh of a materialised view | Yes | |
| Rollback | Yes, as a false alarm | One needless rebuild |
| `TRUNCATE`, `VACUUM FULL`, type change | Only `relfilenode` changes | Why it is read too |
| Table replaced by renaming | Only the `oid` changes | Why it is looked up by name |
| `ADD COLUMN` with a default | Nothing changes | `touch` |
| Crash of PostgreSQL | Counters fall to 0 and can repeat an old value | Compared after every broken connection |
| Partitioned table, view | Parent or view has no counts | Add up partitions, follow `pg_depend` |
| Foreign table, function, read replica | No counters | `refresh` or `touch` |

## 9. Continuous performance

**Budgets.** The stages in section 4 have the same names in the code, in the metrics and in the `Server-Timing` header of a response. A budget is a number in the repository, valid for one machine.

**Reference images ("golden images"), two kinds:**

1. **Exact:** the picture must be identical to the stored one. It catches accidental change. One set per architecture, until we know whether Skia draws identical pixels on both.
2. **True:** similarity to the really covered area, computed by drawing 8 times larger and averaging. It does not depend on the engine. Each colour channel is compared, because SSIM on brightness alone missed wrong colours **[measured]**.

**Gates**

| Gate | When | Rule | Why it can be trusted |
|---|---|---|---|
| Allocated bytes per request | Every pull request | More than 5% worse fails | No noise |
| A/B speed | Every pull request | Old and new version alternate on the same runner, at least 20 pairs; fails if the lower end of the 95% confidence interval is above 5% | Only the ratio counts |
| Drift | Every night | The same comparison with the last release; more than 10% **[estimate]** blocks the next release | Ten changes of 4% each pass one by one and add up to 48% |
| Stage budgets, load test | Every night, on the maintainer's laptop | Stages against section 4; rate rises until p99 exceeds 250 ms | Same machine; open load, so a slow server does not slow the generator |

**Which test on which hardware**

| Hardware | Runs | May claim |
|---|---|---|
| Public CI runner, x86-64 and arm64, 4 cores, free for public repositories ([GitHub](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)) | Unit, contract, both image kinds, allocation, A/B, conformance suites; from package 12 filler against Skia; before v0.2 ends Skia against Blend2D | Ratios |
| Maintainer's laptop, arm64 | Nightly load, large data sets | Trend on this machine |
| Dedicated x86-64, 8 equal cores or more | Capacity, p99 targets, comparison with GeoServer and MapServer | **Capacity. No such machine exists yet, so today we claim none** |

**Harness code is production code.** A benchmark checks its own conditions, such as CPU pinning, and stops when they are not met.

## 10. Keeping an agent-written project healthy

**Contracts first.** `Core` holds every interface. Each contract has a reusable test suite that any implementation must pass.

**Acceptance tests come before the code,** in their own change, reviewed by the maintainer. The implementing change may not edit them.

**Machine rules**

- Architecture test for the table in section 2. Nullable types on, warnings are errors.
- No static mutable state.
- Every generated SQL statement is stored as a text file and compared in tests.
- Everything that reads foreign input is fuzzed: request parameters, filters, TWKB, WKB, and the filler with invalid rings.
- One work package changes one module. A change to `Core` is always a separate pull request.

**What the maintainer reviews by hand**

| Review point | Because |
|---|---|
| Changes in `Core` and to the configuration document | Hard to undo after release |
| Changed reference images, shown side by side | Only a person sees an ugly map |
| Changed budgets, limits and gates | The easiest way to make a failing test pass |
| New dependency or native package | Licence, size, maintenance |
| `unsafe` and native calls | A mistake kills the process, not the request |
| Changed SQL text | Reads the user's database |
| Changes to the measurement harness | See section 9 |

A pull request that contradicts a decision in `design/` must name it.

## 11. Versions, milestones, work packages

| Version | Theme | Content |
|---|---|---|
| **v0.1** | One node, right and predictable | M1 and M2: WMS (1.3.0 and 1.1.1), WFS, PostGIS, PROJ, points, lines and polygons through Skia, polygon overviews, `init`, plan, apply and rollback with files, gates |
| **v0.2** | Speed and look, tiles, labels, cluster | M3: own filler, line overviews, palette PNG. Then WMTS, vector tiles, memory cache and coalescing, labels, GetFeatureInfo, legend, control database with scheduled activation, point overviews, bands, choice of the stroke engine |
| **v0.3** | Raster and breadth | COG (cloud optimised GeoTIFF) and mosaics with raster overview job, JPEG, GeoPackage, OGC API Features, disk cache, import of a subset of SLD |

> **D7. Scope of v0.1: the small version,** as the table says.
>
> **Why filler and line overviews wait,** although the filler is measured and faster: they would add 9 to 17 review sittings before the first user, and they change speed and look, not whether a map appears. Cadastral maps, the first use case, have outlines, which Skia draws either way and which hide the seams.
>
> **What the small version costs:** heavy live maps take about 1.5 times as long with outlines and 2.6 times without (table at D10); fills without outline keep seams where polygons overlap; layers with more than about 1 million roads need a scale range.
>
> **Against both versions:** without cache or palette v0.1 looks heavy next to a server that caches palette pictures: 970 KB per 1024 px map against 287 KB for the same picture with a palette **[measured, both with our own writer]**.
>
> **Reversed by:** a user with a slow link. Then palette PNG moves into v0.1.

**Sizes say what a package costs the reviewer, not the agent. [estimate]** One *sitting* is one pull request of at most 500 changed lines, read in up to two hours. **S:** 1 to 2 sittings. **M:** 3 to 5. **L:** 6 to 12; its first pull request should contain only the acceptance tests. **Stop rule:** if M1 needs more than 60 sittings, stop and cut before M2 starts.

Packages 4, 5, 9 and 12 start from measured prototypes. They are not product code and not part of this repository.

**M1: first map in QGIS.** 27 to 51 sittings **[computed]**. Stopping here leaves a tested reader and a WMS in EPSG:3857: a demonstration, not yet a product.

| No | Package | Size | Acceptance test |
|---|---|---|---|
| 1 | Solution, modules, the contracts of the specification in `Core`, public repository with a secret scan, CI on x86-64 and arm64 | M | Adding a Skia reference to `Engine` in a test branch breaks the build. An empty server starts as a container on both architectures |
| 2 | Measurement harness: small extracts of real data in the repository (buildings, roads, parcels, land use, points), both image checks with the reference drawn 8 times larger, A/B runner | M | Same commit against itself: zero pixel difference, no alarm in 49 of 50 runs. An artificial 10% slowdown is caught. The run stops if CPU pinning fails |
| 3 | Configuration document, style schema, validation, snapshot, digest | M | The example of the specification compiles. 5,000 layers load in under 2 s **[target]**. Changing one layer recompiles exactly one. 1,000 random invalid documents give an error with a line number and no crash |
| 4 | PostGIS reader: table facts, SQL text with margins and sort keys, one batch, TWKB and WKB decoder, cancellation | L | 100,000 random geometries of all types: WKB equals PostGIS's own text output, TWKB within half a unit of the requested digit. Every row of the table of geometry cases. Three layers use one connection. 1 s after a cancel no query runs. A window of 400,000 rows that is at most 10% of the table still uses the spatial index |
| 5 | Sorting, then points, lines and polygons through Skia, safe line settings, PNG writer | L | The same rows in two different orders give the identical picture. The three layers of the example, also cut into 16 tiles without a visible joint. Roads at z12 and z14: at most 60% of the prototype's time without these settings, SSIM to it at least .96. No managed allocation per path. PNG decodes to the same pixels in two other decoders |
| 6 | WMS GetCapabilities and GetMap in EPSG:3857, also 1.1.1; public address, CORS; slots, deadline, memory shares, errors | L | QGIS, OpenLayers and a Leaflet request with default settings show the map, also behind an HTTPS proxy. At twice the capacity accepted requests stay inside the deadline, small maps that are refused get 503 within 2.1 s. Eight maps of 2 million rows at once in a 1 GiB container: refusals, no kill, and memory returns to the starting level. Each row of the limit table in section 6 ends with its sentence |

**M2: v0.1, the technical preview.** 21 to 39 sittings **[computed]**. Stopping here leaves a complete small product.

| No | Package | Size | Acceptance test |
|---|---|---|---|
| 7 | Projection: PROJ, grid, closed formula, axis order, published CRSs, extents, `CRS:84` | L | 20 CRS pairs including TUREF and ED50, 3,000 random boxes: at most 0.1 px against PROJ at 49 points per cell. QGIS shows a TUREF/TM30 layer in the right place over WMS 1.1.1 and 1.3.0. The WMS 1.3.0 conformance suite passes |
| 8 | Revision store in files, admin socket, `init`, `plan`, `apply`, `rollback` | M | Kill the process at 100 random moments during `apply`: the old or the new revision is active, never a mix. `init` on the test database gives a document that `plan` accepts, also before `ANALYZE`. No port answers an administrative request |
| 9 | Overlap check (until then fills are drawn one path each), count grid, polygon overviews, rebuild after data changes | L | 10 million parcels in EPSG:3857 and in TUREF, and a table in degrees: the first request at any zoom takes here at most 0.5 s filled and 1 s outlined at 1024 px, 0.9 and 1.8 s at 2560 x 1440 **[target]**. SSIM fill only at least .95 with cells up to 0.5 px and .93 up to 0.83 px; with outlines .92 and .87, brightness within 10 of 255. A 4096 x 4096 px map of the densest place is drawn. Build and serve in a 512 MiB container |
| 10 | WFS: pages, filters, GML, GeoJSON, stored query, `hits` | L | QGIS loads all of 1 million small and all of 30,000 very large polygons, each key once. A coordinate that cannot be projected gives an error, never a cut-off page. 50 clients reading 10 KB/s do not slow a map request, and 1 KB/s is disconnected. The "Simple WFS" conformance suite passes |
| 11 | One-command package, 24 hour load test, documentation | M | On an empty machine one command and a connection string lead to a draft, and the `apply` it shows to a map in QGIS. After 24 hours memory is at the starting level |

**M3: speed and look.** Package 12 is the first one after the release. Then the rest of v0.2, in the order users need it.

| No | Package | Size | Acceptance test |
|---|---|---|---|
| 12 | Coverage buffer: stamp and own filler | L | Gate of D9, now on x86-64 too. Parcels at z13: at most 1.5% light pixels. The fuzz cases of the prototype, among them coordinates with NaN, infinity and 1e30, change no pixel outside the picture. A self-crossing ring at least 20 px wide keeps 99% of its non-zero area. How stamps and Skia's outlines combine in one layer is measured |
| 13 | Line overviews | M | SSIM at least .95, also in a second region and with dashes |

**What to cut from M2, in this order:** the WFS conformance suite as a release condition (the QGIS test stays); visible share for overlaps (such layers draw live up to the ceiling); WMS 1.1.1; CRS beyond 3857, 4326 and TUREF. **Never cut:** gates, rollback, row ceiling, slots, deadlines.

## 12. Decisions

| No | Decision | Evidence | What would reverse it |
|---|---|---|---|
| D1 | Overviews are built before activation; requests wait inside their deadline | QGIS source; build times **[measured]** | Builds above half the deadline for common tables |
| D2 | Above the budget: live, counted, stop at 2 million rows or 128 MB of waiting rows | Planner errors **[measured]** | More than 1% of heavy requests stopped |
| D3 | Polygons are never joined into one path | +40 to 90% time, fails with mixed styles **[measured]** | Filler fails its gate |
| D4 | Overviews for polygons (v0.1) and lines (package 13); points in v0.2 | Lines .953, visible share .999 **[measured]** | Lines below .93 elsewhere |
| D5 | Slots = cores | 19.1 against 14.9 maps/s **[measured]** | p99 20% worse on 8 equal cores |
| D6 | Counters as a hint, `touch`, opt-in schedule elsewhere | Delays and crash behaviour **[measured]** | Changes unseen for more than 60 s |
| D7 | Small v0.1 in two milestones, filler directly after it | 9 to 17 review sittings **[computed]** | A user with a slow link |
| D8 | Row order: advise only | 27 s to sort 10.4 million rows **[measured]** | Users who cannot sort, cold reads above 0.5 s |
| D9 | Own filler (package 12), Skia for strokes | Faster on 13 of 13 views, 5.2 million fuzzed polygons **[measured, arm64]** | Its gate on x86-64 |
| D10 | Budget 250,000 per map; finest level: at most 600,000 rows in the densest full-screen window | z13: 625 MB, 7.2 s **[measured]** | More than twice the time per row on x86-64 or cold tables |
| | All overviews in EPSG:3857 | 3.8 against 3.7 s to build **[measured]** | A TUREF map that fails the gates or takes three times the resampling time |
| | One process | Moving raw images costs more than it protects **[estimate]** | A native crash in fuzzing or in the 24 hour test |
| | All layer queries in one batch | p50 35.9 to 14.3 ms at 10 ms latency **[measured]** | A common connection pooler that breaks batches |
| | Sorted in our server, each layer drawn after its last row | `ORDER BY` takes 2.4 to 5.2 times as long **[measured]** | Waiting rows fill more than half the maps share in the load test |
| | `random_page_cost = 1.1` on our connections | 198 instead of 1,164 ms **[measured]** | Tables on spinning disks; the value is a setting |
| | ThreadPool with raised MinThreads | As good as dedicated threads **[measured]** | p99 of cached answers above twice that of dedicated threads on 8 equal cores |
| | TWKB for maps, WKB for WFS | p50 43 to 70% lower at 1 Gbit/s **[measured]** | PostgreSQL CPU is the limit in a typical setup; the setting exists |
| | No NetTopologySuite on the map path | 15 times the allocation **[measured]** | Nothing foreseeable: the decoder exists |
| | PROJ plus 17 x 17 grid | 26 to 0.6 ms; largest error 0.107 px before the stricter test **[measured]** | An error above 0.1 px that passes the new test points |
| | Switch to the overview by rows from the count grid | 6 wrong views in 6,000 **[measured]** | Grid out of date after large changes |
| | Own PNG writer | 2.0 to 2.5 times faster **[measured]** | A library that is within 20% |
| | WFS page finished before the first byte, large ones in a file, never shortened | `numberReturned` **[source: wfs.xsd]**, QGIS paging **[source]** | Clients that give up before a large page is ready |
| | Native memory in fixed shares, taken in steps | Reasoning; **not measured** | A share that is often empty while others are free |
| | Skia for strokes and text | Works, safe settings save about half **[measured]** | Own stroker or Blend2D at least 1.5 times faster on x86-64 |
| | GDAL as block reader | Own warp 4 to 29 times faster, GDAL scales to 8 threads **[measured]** | Remote files exhaust the pool: then a COG reader of our own beside it |
| | Immutable snapshot, PostgreSQL only | Reasoning and the failures of other servers; **not measured** | Activation skew above 1 s with 3 nodes, or a memory peak at the switch |
| | .NET 10 with JIT, not AOT: keeps the diagnostic tools | Reasoning; **not measured** | AOT within 5% speed and clearly smaller |

## 13. Risks, unknowns, questions

| Risk or unknown | Effect | How and when we find out |
|---|---|---|
| No x86-64 measurement at all | Every ratio may shift, above all strokes and filler | Packages 2, 5 and 12, public CI runner |
| **Tables that are not in memory.** All times here are from cached tables | Live maps near the budget could take several times as long | Package 9, with a table larger than memory |
| TUREF itself and tables in degrees were not measured, only EPSG:2154 | Softer or slower overviews in the CRS most Turkish cadastres use | Package 9, with Turkish open data reprojected to TUREF/TM30 |
| No user with own tables yet, only open data | Unusual tables, styles and habits show up late | The first user after the preview; the geometry cases of the specification cover the known ones |
| Waiting rows under load: many heavy maps at once | 503 although the CPU is free | Package 6 |
| Overview builder with little memory: the prototype needed 217 MB at z13, its share in a 512 MiB container is 43 MB | Slower builds, or 1 GiB as the smallest container | Package 9 |
| **Self-intersecting rings.** The overview takes the area of a ring by its direction; where parts of opposite direction meet in one pixel, cover is lost | Small gaps in the overview, with the filler also on the map | Packages 9 and 12; `plan` samples `ST_IsValid` |
| Native memory grows over days | One leak takes the whole node down | 24 hour test before release |
| Skia releases often | Pictures change with an update | Version pinned, exact images decide |
| Cluster protocol exists only on paper | Split or stuck activation | v0.2: three containers, cut connections, count revisions |
| ED50 in Turkey | Metre-level errors. Whether an official, open datum grid exists is unknown | Package 7: name the PROJ operation used in `plan` |
