<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo-dark.svg">
    <img src="assets/logo.svg" alt="Mapvolt" height="64">
  </picture>
</h1>

[![CI](https://github.com/ctnkyrd/mapvolt/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/ctnkyrd/mapvolt/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/ctnkyrd/mapvolt?include_prereleases&label=release&color=2f81f7&labelColor=17211e)](https://github.com/ctnkyrd/mapvolt/releases)
[![Homebrew: with alpha.2](https://img.shields.io/badge/homebrew-with_alpha.2-fbb040?labelColor=17211e&logo=homebrew&logoColor=white)](#state)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?labelColor=17211e)](global.json)

Mapvolt is an open source map server written in .NET 10. It reads PostGIS and serves maps over WMS and
features over WFS. It implements the operations GetCapabilities and GetMap of OGC WMS 1.3.0 and 1.1.1, and
GetCapabilities, DescribeFeatureType and GetFeature of OGC WFS 2.0.0.

The goals are one command to install, speed without tuning, predictable behaviour under load, and
configuration that is planned, versioned and reversible.

![Map of the historic peninsula of Istanbul in dark colours, with mosques and landmarks in yellow](assets/demo-night.png)

*The demo below, drawn by Mapvolt from PostGIS in its "night" style. Contains
information from [OpenStreetMap](https://www.openstreetmap.org/copyright), made available under the
[Open Database License](https://opendatacommons.org/licenses/odbl/1-0/). © OpenStreetMap contributors.*

## State

Early development. The [releases](https://github.com/ctnkyrd/mapvolt/releases) are previews, source only, and
nothing here is ready for production. The first version is small on purpose. What works today:

- WMS 1.3.0 and 1.1.1: GetCapabilities and GetMap as PNG, in EPSG:3857
- WFS 2.0.0: GetCapabilities, DescribeFeatureType and GetFeature, by GET, as GML 3.2 and GeoJSON, in pages,
  with `BBOX` and `FILTER`
- tables and views of PostGIS in EPSG:3857 or EPSG:4326, read only
- styles with rules by attribute and scale, outlines with casing, dashes, five symbols
- a database that is down costs only its own layers, also at the start; they come back without a restart
- limits for time, rows and memory on every request; what is refused says why and what to change

Not yet: other coordinate systems, labels, GetFeatureInfo, `plan` and `apply`, and login. A container image
and a Homebrew package are planned for `v0.1.0-alpha.2`. Connection poolers such as PgBouncer are not supported yet.

## Try it

With Docker, one command starts Mapvolt and a database with a part of Istanbul:

```
docker compose -f demo/compose.yaml up --build --wait
```

Then open the file `demo/index.html` in a browser, or add `http://127.0.0.1:8080/wms` to QGIS as a WMS server. The
first start builds two images, so it takes longer. The page loads Leaflet from unpkg.com. The colours are in `demo/mapvolt.yaml`: change one, run
`docker compose -f demo/compose.yaml restart mapvolt`, and reload the page. `down -v` instead of `up` removes everything.

## Use your own data

You need the .NET SDK 10.0.302 or a later 10.0 feature band, and a database with PostGIS.

Write `mapvolt.yaml`. One layer is enough, and without `styles` it gets a simple one:

```yaml
version: 1
sources:
  city: { type: postgis, connection: "env:CITY_DB" }
layers:
  buildings:
    source: city
    table: osm.buildings
  roads:
    source: city
    table: osm.roads
    styles:
      default:
        rules:
          - when: { class: motorway }
            stroke: { color: "#f0a050", width: 4, casing: { color: "#804010", width: 1 } }
          - scale: { to: 50000 }
            stroke: { color: "#909090", width: 1.5 }
```

Then start the server:

```
export CITY_DB="Host=localhost;Port=5432;Database=city;Username=reader;Password=..."
dotnet run --project src/Mapvolt.Host -c Release -- serve --config mapvolt.yaml
```

The password stays in the environment. The document with a password in it is refused, and the log never
shows it. Use a database role that can only read what may be public.

Open `http://127.0.0.1:8080/` for the address of the service, and add that address to a WMS client. The
server listens on `127.0.0.1:8080`. Change it with `--listen` or `MAPVOLT_LISTEN`, for example
`--listen 0.0.0.0:8080`. **There is no login**, so open other addresses only on a network you trust.
The features of a layer come over WFS at `http://localhost:8080/wfs`. In QGIS: Layer, Add WFS Layer, a new
connection with that URL, then Connect. With GDAL, one layer into a GeoPackage:

```
ogr2ogr -f GPKG out.gpkg WFS:"http://localhost:8080/wfs" mapvolt:roads
```

`/health/live` answers when the process runs, `/health/ready` when every layer was checked once. A database that
is down does not stop the start: the state is `degraded`, its layers answer 503, and they come back with it.

Or build the image and run it. The top of the `Dockerfile` has both commands. Give the container
1 GB of memory, and 15 seconds to stop (`--stop-timeout 15`): a running map may take up to 10 seconds, and Docker
ends the process after 10.

On Linux without the image, set two variables before the start. The C library (glibc) otherwise keeps freed
memory, and under load the process grows far beyond its own limit:

```
export MALLOC_MMAP_THRESHOLD_=32768 MALLOC_TRIM_THRESHOLD_=1048576
```

## Clients

Checked by scripts with QGIS 3.44.16, GDAL 3.14.0dev, Leaflet 1.9.4, OpenLayers 10.11.0, MapLibre GL JS 6.22.0
and OWSLib 0.36.0, see `tests/clients`. The map format is PNG only, so a client that asks for JPEG by default,
such as the WMS driver of GDAL, needs `FORMAT=image/png`. This says nothing about other versions of these programs.

## Build and test

```
dotnet build
dotnet test
dotnet tool restore
dotnet csharpier check .
```

Packages come from nuget.org only (see `nuget.config`). Tests that need PostGIS are skipped unless
`MAPVOLT_TEST_DB` holds a connection string. They create and drop tables, so give them a database of their
own with "test" in its name; `tests/database/Dockerfile` builds one.

## Layout

| Folder | Content |
|---|---|
| `src/Mapvolt.Core` | Contracts shared by all modules. Uses only the .NET base library |
| `src/Mapvolt.*` | One module each. The module table is in `CLAUDE.md` |
| `tests/` | Architecture, acceptance, module and client tests |

## Licence

Apache License 2.0, see `LICENSE` and `NOTICE`. Software by others is listed in `THIRD-PARTY-NOTICES.md`.

The map data in `demo/data/istanbul.sql.gz` comes from OpenStreetMap and is under the Open Database License 1.0, see
`demo/data/README.md`. The program stays under Apache 2.0.
