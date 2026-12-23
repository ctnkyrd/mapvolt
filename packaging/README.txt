Mapvolt: a map server for PostGIS, with WMS 1.3.0 and 1.1.1 and WFS 2.0.0.

You need a PostGIS database and a table with geometries in EPSG:3857 or EPSG:4326. Use a database role that can only
read what may be public, never a superuser. Write each table as schema.table, as in the example below. SECURITY.md
at https://github.com/ctnkyrd/mapvolt says what else to check.

1. Write the document mapvolt.yaml (here, the table is public.roads: use your own). "./mapvolt init --help" says how to
   get a draft of it from your database instead:

    version: 1
    sources:
      city: { type: postgis, connection: "env:CITY_DB" }
    layers:
      roads:
        source: city
        table: public.roads

2. Start the server (it listens on 127.0.0.1:8080, and without "clients" in the document every layer is public). The
   password stays in the variable and never goes into the document:

    export CITY_DB="Host=localhost;Database=city;Username=reader;Password=..."
    ./mapvolt serve --config mapvolt.yaml

3. See a map. Open http://127.0.0.1:8080/ : the page lists your layers. In a browser, this address draws the whole
   world as one picture (use a smaller BBOX if the table is big: the answer says what to change):

    http://127.0.0.1:8080/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=roads&STYLES=&CRS=EPSG:3857&BBOX=-20037508,-20037508,20037508,20037508&WIDTH=800&HEIGHT=800&FORMAT=image/png

   In QGIS, add http://127.0.0.1:8080/wms as a WMS connection (Layer, Add Layer, Add WMS/WMTS Layer, New), and ask for
   the image format PNG. The features come over WFS at http://127.0.0.1:8080/wfs (Layer, Add Layer, Add WFS Layer).

To change the document without a restart, start the server with a data directory in place of --config, and send the
document to it from a second terminal, in the same folder:

    ./mapvolt serve --data-dir mapvolt-data
    ./mapvolt apply mapvolt.yaml --data-dir mapvolt-data

The server reads CITY_DB from its own environment, so set it in the terminal of the server. "plan" shows first what
a document changes, and "rollback" takes a change back. See "Change a running server" in the README at https://github.com/ctnkyrd/mapvolt.

To restrict layers to named clients with access keys, see the section "Access keys" of the README at
https://github.com/ctnkyrd/mapvolt. "./mapvolt key new <client>" makes a key.

The keys of the document (styles, limits, a title, more layers) are listed in section 1.2, "All keys", of
design/v0.1-specification.md at https://github.com/ctnkyrd/mapvolt, and the README there has more examples. Not every
key of that list is built yet: the README there says what works today. "./mapvolt --help" shows only the commands and
the options, not the document and not the limits.

What is in this folder
    mapvolt                  the start script. Always start Mapvolt with it, also from a link
    lib/                     the program with the .NET runtime inside. .NET does not have to be installed
    LICENSE, NOTICE          the licence of Mapvolt (Apache License 2.0)
    THIRD-PARTY-NOTICES.md   the software of others inside this folder, with its licences
    licenses/                the licence texts and notices of the .NET runtime and of the packages inside lib/

Linux
    The start script sets MALLOC_MMAP_THRESHOLD_=32768 and MALLOC_TRIM_THRESHOLD_=1048576, unless they are set
    already. Without them the memory of a long running process grows far beyond its limit.
    Needs glibc 2.27 or newer (Ubuntu 18.04, Debian 10, or newer) and libstdc++. It is built for glibc, not for
    musl (Alpine): use the container image there. A database connection with TLS needs OpenSSL 3 (libssl3).
    If the start says "lib/mapvolt: not found" although the file is there, the C library is missing or the archive is
    for another processor (uname -m: x86_64 needs linux-x64, aarch64 needs linux-arm64).

macOS (Apple silicon and Intel)
    The program is signed ad hoc, not with an Apple Developer ID, and it is not notarized. A browser marks the
    downloaded archive, and macOS then refuses to start the program. Before you unpack the archive (tar in the
    terminal passes the mark on to every file), check it, remove the mark from that one file, and unpack it:

        shasum -a 256 --check --ignore-missing SHA256SUMS
        xattr -d com.apple.quarantine mapvolt-<version>-osx-<arch>.tar.gz
        tar -xzf mapvolt-<version>-osx-<arch>.tar.gz

    If the folder is unpacked already, remove the mark from the whole folder:

        xattr -dr com.apple.quarantine <folder>

    This switches off the check of macOS for these files. The checksum shows an intact download, not who built it.
    A download with curl, or with "brew install ctnkyrd/tap/mapvolt", carries no such mark.
    The osx-x64 archive on a Mac with Apple silicon needs Rosetta ("softwareupdate --install-rosetta").
