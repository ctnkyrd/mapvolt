<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/logo-dark.svg">
    <img src="assets/logo.svg" alt="Mapvolt" height="64">
  </picture>
</h1>

[![CI](https://github.com/ctnkyrd/mapvolt/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/ctnkyrd/mapvolt/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/ctnkyrd/mapvolt?include_prereleases&label=release&color=2f81f7&labelColor=17211e)](https://github.com/ctnkyrd/mapvolt/releases)
[![Homebrew: ctnkyrd/tap/mapvolt](https://img.shields.io/badge/homebrew-ctnkyrd%2Ftap%2Fmapvolt-fbb040?labelColor=17211e&logo=homebrew&logoColor=white)](#install)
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

Early development. The [releases](https://github.com/ctnkyrd/mapvolt/releases) are previews, and nothing here is
ready for production. The first version is small on purpose. What works today:

- WMS 1.3.0 and 1.1.1: GetCapabilities and GetMap as PNG, in EPSG:3857, EPSG:4326 and, with 1.3.0, CRS:84
- WFS 2.0.0: GetCapabilities, DescribeFeatureType and GetFeature, by GET, as GML 3.2 and GeoJSON, in pages,
  with `BBOX` and `FILTER`
- tables and views of PostGIS in EPSG:3857 or EPSG:4326, read only
- styles with rules by attribute and scale, outlines with casing, dashes, five symbols
- a database that is down costs only its own layers, also at the start; they come back without a restart
- limits for time, rows and memory on every request; what is refused says why and what to change
- access keys: a layer can be restricted to named clients, who send a key as HTTP Basic or Bearer
- `mapvolt init`: a first configuration document, drafted from the tables of your database
- changes without a restart: `plan`, `apply`, `history`, `rollback`, `show` and `status`, for a server with a
  data directory (see [Change a running server](#change-a-running-server))

Not yet: other coordinate systems, labels, GetFeatureInfo and keys in the address. `plan` draws no test map, no
command removes old revisions, and a data directory takes one server only. Connection poolers such as PgBouncer are
not supported yet.

## Try it

With Docker, one command starts Mapvolt and a database with a part of Istanbul:

```
docker compose -f demo/compose.yaml up --build --wait
```

Then open the file `demo/index.html` in a browser, or add `http://127.0.0.1:8080/wms` to QGIS as a WMS server. The
first start builds two images, so it takes longer. The page loads Leaflet from unpkg.com. The colours are in `demo/mapvolt.yaml`: change one, run
`docker compose -f demo/compose.yaml restart mapvolt`, and reload the page. `down -v` instead of `up` removes everything.

## Install

Each release has a container image, archives for Linux and macOS with the .NET runtime inside, and a formula for
Homebrew. All of them are previews.

```
docker pull ghcr.io/ctnkyrd/mapvolt:0.1.0-alpha.4
brew install ctnkyrd/tap/mapvolt
```

The archives (`mapvolt-<version>-<system>.tar.gz` for linux-x64, linux-arm64, osx-arm64 and osx-x64) and
`SHA256SUMS` are on the [releases](https://github.com/ctnkyrd/mapvolt/releases) page. The `README.txt` inside says
how to start the server, and what macOS needs before the first start of a downloaded archive.

The image takes the document from the host and the connection string from the environment:

```
docker run --rm -p 127.0.0.1:8080:8080 -e CITY_DB \
  -v "$PWD/mapvolt.yaml:/etc/mapvolt/mapvolt.yaml:ro" \
  ghcr.io/ctnkyrd/mapvolt:0.1.0-alpha.4 serve --config /etc/mapvolt/mapvolt.yaml
```

The image does not run as root, so the document must be readable for everyone. In `CITY_DB`, `localhost` is the
container itself: use the address of the database.

## Use your own data

You need a database with PostGIS, and Mapvolt from a release (see [Install](#install)) or the .NET SDK 10.0.302
or a later 10.0 feature band to run it from the source.

Let `mapvolt init` write the first document. It reads the tables of the database and only sends reads.

```
export CITY_DB="Host=localhost;Port=5432;Database=city;Username=reader;Password=..."
mapvolt init --source env:CITY_DB --output mapvolt.yaml
```

**Read the draft before you serve it.** Every table that the server can publish is a layer in it, and without `clients`
every layer is public. The other tables stand at its end, each with the reason and what to do. `--schema osm` reads one
schema only, and `--source file:/path` takes the connection from a file. Use a role with `SELECT` on only what may be
public: `init` refuses a superuser. It never replaces a file. Write the draft to a folder of your own.

To make such a role, run these lines in psql as the owner of the tables, one `GRANT SELECT` for each table that may be
public. Creating the role needs a superuser or a role with `CREATEROLE`:

```
CREATE ROLE reader LOGIN;
\password reader
GRANT USAGE ON SCHEMA osm TO reader;
GRANT SELECT ON osm.roads TO reader;
```

Only you can read a file that `--output` wrote. Before you give it to the image, run `chmod 644 mapvolt.yaml`: the
program in the image is another user.

With the image, leave out `--output` and send the draft to a new file on the host. The `>` of the shell
empties a file that exists, also when the command fails, so never name your present document there. If the command
fails, do not use the file:

```
docker run --rm -e CITY_DB ghcr.io/ctnkyrd/mapvolt:0.1.0-alpha.4 init --source env:CITY_DB > draft.yaml
```

The exit code is 0 for a draft with layers, 2 for a draft without, 1 if there is no complete draft, and 64 for wrong use.

Or write `mapvolt.yaml` yourself. One layer is enough, and without `styles` it gets a simple one:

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

Write every table as `schema.table`, as above. A name without a schema is refused.

Then start the server, with `CITY_DB` set as above:

```
mapvolt serve --config mapvolt.yaml
```

From the source, write `dotnet run --project src/Mapvolt.Host -c Release --` in place of `mapvolt`.
To change the document without a restart, see [Change a running server](#change-a-running-server).

The password stays in the environment. The document with a password in it is refused, and the log never
shows it. Use a database role that can only read what may be public, never a superuser.
[SECURITY.md](SECURITY.md#what-to-know-before-you-run-it) says what else to check.

Mapvolt reads with the search path `pg_catalog`. A function that a published view calls must write the schema of
each name in it (`public.roads`, not `roads`), or set its own search path.

Open `http://127.0.0.1:8080/` for the address of the service, and add that address to a WMS client. The
server listens on `127.0.0.1:8080`. Change it with `--listen` or `MAPVOLT_LISTEN`, for example
`--listen 0.0.0.0:8080`. **Without `clients` every layer is public** (see [Access keys](#access-keys)), so open
other addresses only on a network you trust.
The features of a layer come over WFS at `http://localhost:8080/wfs`. In QGIS: Layer, Add WFS Layer, a new
connection with that URL, then Connect. With GDAL, first
the names of the layers, then one layer into a GeoPackage. A draft of `init` puts the schema into the name, for example
`osm_roads`:

```
ogrinfo -so WFS:"http://localhost:8080/wfs"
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

## Change a running server

A server with a data directory takes a new document without a restart, and keeps the earlier ones, so that you can
take a change back. These commands are new: they are in the source now, and come with the first release after
0.1.0-alpha.4.

Keep `--config` when the document is a file that you edit and a restart after a change is fine: it is the simple way.
Use a data directory when a change must not need a restart, or when you want to see it first and take it back. If your
server runs with `--config` today, start at [From --config to revisions](#from---config-to-revisions).

Stop the server of the steps above, and start one with a data directory, with a database user that can only read what
may be public, such as the role `reader` of [Use your own data](#use-your-own-data). Without `--data-dir` the server
uses `/var/lib/mapvolt`, which a normal user cannot write:

```
export CITY_DB="Host=localhost;Port=5432;Database=city;Username=reader;Password=..."
mapvolt serve --data-dir "$HOME/mapvolt-data"
```

In a second terminal, in the folder of your document, name the same directory once, or add `--data-dir` to each
command:

```
export MAPVOLT_DATA_DIR="$HOME/mapvolt-data"
mapvolt apply mapvolt.yaml
```

The first `apply` makes revision 1. `env:CITY_DB` in a document is read from the environment of the **server**, not of
this terminal. For a source with a new variable, set it and start the server again.

After that, `plan` shows what a changed document would do, and `apply` needs the `--base` that `plan` printed. The
output below is real, from a test table of parcels: the document got a style rule for disputed parcels and a second
layer, `disputed`.

```
$ mapvolt plan mapvolt.yaml
Compared with revision 1 (active).

  ~ parcels   style "default", rule 1 added: when.status disputed, fill #f0c0a0, stroke.color #a05030, st...
  + disputed  added: table cadastre.parcels from source city

  0 layers unchanged.

Clients can still use every layer, style, service, column and coordinate system, with the same rights. What clients get back can change: see the lines above.

Valid. Nothing has changed yet.
Tables, columns and styles were checked. No map was drawn.
To activate: mapvolt apply mapvolt.yaml --base 1

$ mapvolt apply mapvolt.yaml --base 1
...
Revision 2 is active and maps are served from it.
To undo: mapvolt rollback 1

$ mapvolt rollback 1
...
Clients lose:
  layer "disputed"

Revision 3 is active and maps are served from it. It has the content of revision 1 and replaces revision 2.
To undo: mapvolt rollback 2
Not taken back: the data in your tables, their columns, and passwords.
Your own document may still hold what you just took back. Get this revision into a new file:
  mapvolt show 3 > mapvolt-3.yaml
```

`plan` draws no map, so look at your maps after `apply`. It exits with 0, with 2 when the change is valid but has
warnings, and with 1 when it is refused. If somebody else applied since your `plan`, `apply` refuses and says what
changed.

`mapvolt status` shows the active revision, the sources and the layers. `mapvolt history` lists the revisions by
number and time, not by what changed. To see what going back to one would change, give it to `plan`:

```
mapvolt show 1 | mapvolt plan -
```

Write the output of `show` to a new file only: the shell empties an existing one before the command runs.

### In a container

Use a named volume for the data directory: the image runs as user 1654, and some folders of a host allow no socket.
The commands run inside the container, so a document goes in on standard input (`-`):

```
docker run -d --name mapvolt --memory 1g --stop-timeout 15 -p 127.0.0.1:8080:8080 -e CITY_DB \
  -v mapvolt-data:/var/lib/mapvolt <image>
docker exec -i mapvolt dotnet /app/mapvolt.dll apply - < mapvolt.yaml
# edit mapvolt.yaml, then:
docker exec -i mapvolt dotnet /app/mapvolt.dll plan - < mapvolt.yaml
docker exec -i mapvolt dotnet /app/mapvolt.dll apply - --base 1 < mapvolt.yaml
docker exec mapvolt dotnet /app/mapvolt.dll rollback 1
```

In `CITY_DB`, `localhost` is the container itself.

### From --config to revisions

Your server with `--config` keeps serving until step 3. `<folder>` is a new, empty folder that the running server does
not use.

1. Start a second server beside it, with the same variables (for example `CITY_DB` and `MAPVOLT_KEYS`) but without
   `MAPVOLT_CONFIG`: `mapvolt serve --data-dir <folder> --listen 127.0.0.1:8081`
2. In another terminal: `mapvolt apply mapvolt.yaml --data-dir <folder>`. Then look at your layers at
   `http://127.0.0.1:8081`.
3. Stop both. Start the server as you started the old one, with `--data-dir <folder>` in place of `--config` or
   `MAPVOLT_CONFIG`, and change that in your service file too, if one starts it. No maps are served until it is up.
4. Check: `mapvolt status --data-dir <folder>`

While both run, they need memory and database connections twice. To go back, start the old server as before. If it
says that its directory holds revisions, add `--data-dir` with another, empty folder.

In containers the steps are the same. The second container gets the `-e` and `-v` options of the old one without the
document, a volume that does not exist yet, and port 8081:

```
docker run -d --name mapvolt-new -p 127.0.0.1:8081:8080 -e CITY_DB -v mapvolt-data:/var/lib/mapvolt <image>
docker exec -i mapvolt-new dotnet /app/mapvolt.dll apply - < mapvolt.yaml
```

Look at your layers at `http://127.0.0.1:8081`. Then run `docker stop <old> mapvolt-new` and `docker rm mapvolt-new`,
and start the new container with the port, `-e`, `-v` and limit options of the old one, with
`-v mapvolt-data:/var/lib/mapvolt`, and without `serve --config`. To go back, stop it and run your old command again,
without the volume.

### What is kept, and the limits

- The data directory holds every revision as it was sent. Revisions are never deleted, so a password never belongs in
  a document: `apply` refuses one that holds the password of one of its sources. `rollback` brings back an older text
  as it is, and names the lines that hold a password.
- `rollback` brings back the document only: not the data in your tables or their columns, not the values behind `env:`
  and `file:`, not the file of access keys.
- A document that differs only in comments is not stored. After a restart the server serves the active revision.
- The commands work on the machine or in the container of the server, not over the network. A server that was started
  with `--config` takes none.
- A client that reads a layer over WFS page by page can meet a change between two pages: features can then be missing
  or appear twice. Only the header `Mapvolt-Revision` of the answers shows it.
- Around a change, the old and the new database connections exist side by side for a short time. Leave room for them
  if the database limits the connections of the role.

## Access keys

Without `clients` every layer can be read by everyone who reaches the server. To restrict a layer, name the
clients, and say for every layer who may read it:

```yaml
clients:
  planning:
  portal:
layers:
  roads:
    source: city
    table: osm.roads
    access: { public: all }
  parcels:
    source: city
    table: cadastre.parcels
    access: { planning: all, portal: map }
```

`all` means maps (WMS) and features (WFS); `map` or `features` gives one of them. With `clients` every layer
needs `access`: a layer without it is an error, never public. A key never stands in the document; one there is
refused.

Make a key for a client:

```
mapvolt key new planning
```

In the container image the program is `dotnet /app/mapvolt.dll`, so run
`docker exec <container> dotnet /app/mapvolt.dll key new planning`. Use `docker exec`, not `docker run`, so that
the key does not land in the log of a container. The command writes
no file. It prints the key once, and a line with its hash. Write that line into a file whose first line is
`{"format":1}`, and name the file in `MAPVOLT_KEYS`. The server notices a change of the file within about 2 s
**[measured]**. To revoke a key, add `"revoked":"2026-12-15"` to its line or delete the line.

A client sends the key as the password of HTTP Basic (the user name is ignored) or as `Authorization: Bearer`, never
in the address. In QGIS use a Basic login, or the "API header" method with `Authorization`. GDAL sends Basic with
`GDAL_HTTP_USERPWD=any:KEY` in the environment (for WFS not as `-oo`); do not set `GDAL_HTTP_AUTH=ANY` or `ANYSAFE`,
because GDAL then sends the key only after a 401 and sees only the public layers. A layer that a client may not read
looks to it like a layer that does not exist. Answers to a request with a key are never stored by caches
(`Cache-Control: no-store`), and no log line holds a key. Mapvolt ends no TLS: where the network is not trusted, put a
proxy with TLS in front, or keys travel readable. A key typed by mistake into `LAYERS` or `TYPENAMES` comes back in
the error text to whoever sent it. A browser that holds a Basic login for the server may send it with pictures that a
foreign page loads from there.

## Clients

Checked by scripts with QGIS 3.44.16, GDAL 3.14.0dev, Leaflet 1.9.4, OpenLayers 10.11.0, MapLibre GL JS 6.22.0
and OWSLib 0.36.0, see `tests/clients`. The map format is PNG only, so a client that asks for JPEG by default,
such as the WMS driver of GDAL, needs `FORMAT=image/png`. This says nothing about other versions of these programs.

### Notes for WFS clients

What the client tests saw, on small test tables. A page holds 10,000 features by default (`limits.page_features`).

- **Pages.** GML without `COUNT` gives the first page and a `next` address. GeoJSON without `COUNT` and without
  `STARTINDEX` is refused with 400 when the layer has more than one page, so that a map is never shorter than its table.
  In OpenLayers send `COUNT` and read on with `STARTINDEX` or the `next` link, or load by box. A plain `url` source on
  such a layer fails and shows no features **[measured]**.
- **One layer per request.** `TYPENAMES` with two layers is refused, joins are not supported **[measured]**.
- **OWSLib 0.36.0.** `getfeature(filter=...)` sends the filter as `QUERY`. The server refuses it with a text that says to
  send `FILTER`, so put `FILTER` into the URL yourself. `bbox=`, `maxfeatures` and `startindex` work **[measured]**.
- **GDAL 3.14 development build.** It follows the pages by itself. `-spat` goes to the server as a `FILTER` with a box,
  and the rows are those of `ST_Intersects` in PostGIS **[measured]**, with the box in the CRS of the layer or with
  `-spat_srs EPSG:4326`. With `-spat` and `-t_srs` together GDAL sends the box in the target CRS without a `srsName`.
  WFS 2.0 reads such a box in the CRS of the layer, so the server refuses it rather than answer with the wrong rows.
  Put `SRSNAME` with the same CRS as `-t_srs` into the address, for example
  `WFS:"http://localhost:8080/wfs?SRSNAME=EPSG:4326"` with `-t_srs EPSG:4326`: 35 of 35 rows in the test **[measured]**.
  Another CRS there gives 0 rows without an error. Or do it in two steps: `ogr2ogr` with `-spat` into a GeoPackage,
  then `ogr2ogr -t_srs` from that file (19 of 19 rows in the test) **[measured]**.
- **Text columns.** A text column compares as text, also when it holds digits: `code < '103'` returned `'1000'` and not
  `'99'` or `'2'`, as PostgreSQL does in the test database **[measured]**.
- **QGIS 3.44.16, categories.** QGIS writes one comparison for each category that is on. The query may have 32 KB. With
  values of 13 characters, 149 categories on worked, and 159 got a text that asks for fewer values. With 299 the request
  line was over 40 KB, the server answered "URI Too Long", and QGIS showed no features and none of our text
  **[measured]**. QGIS 3.44 does not send the filter of a style by itself, so the test used the filter of the style as the
  filter of the layer.
- **QGIS 3.44.16, columns and geometry.** A column called `1 bad name` appears as `_x0031__x0020_bad_x0020_name`. An
  `interval` arrives as text in ISO 8601, a `bytea` as Base64 text **[measured]**. A column that holds points and lines
  is announced as `gml:GeometryPropertyType`; QGIS took such a layer as MultiPoint and read all 4 features, two of them
  lines **[measured]**.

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
