Mapvolt: a map server for PostGIS, with WMS 1.3.0 and 1.1.1.

Start (the server listens on 127.0.0.1:8080, and there is no login):

    export CITY_DB="Host=localhost;Database=city;Username=reader;Password=..."
    ./mapvolt serve --config mapvolt.yaml

Then open http://127.0.0.1:8080/ for the address of the service. The configuration document, the limits and the
other commands are explained at https://github.com/ctnkyrd/mapvolt and by "./mapvolt --help".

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

macOS (Apple silicon and Intel)
    The program is signed ad hoc, not with an Apple Developer ID, and it is not notarized. A browser marks the
    downloaded archive, and macOS then refuses to start the program. Before you unpack the archive (tar in the
    terminal passes the mark on to every file), check it, remove the mark from that one file, and unpack it:

        shasum -a 256 --check --ignore-missing SHA256SUMS
        xattr -d com.apple.quarantine mapvolt-<version>-osx-<arch>.tar.gz
        tar -xzf mapvolt-<version>-osx-<arch>.tar.gz

    This switches off the check of macOS for this file. The checksum shows an intact download, not who built it.
    A download with curl, or with "brew install ctnkyrd/tap/mapvolt", carries no such mark.
