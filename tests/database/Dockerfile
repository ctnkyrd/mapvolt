# PostgreSQL with PostGIS for the tests. Builds on x86-64 and arm64.
# The digest names the list of all architectures. Update the version and the digest together.
FROM postgres:17.12@sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9
# The server is installed again together with PostGIS: the package is built against the newest
# minor version, and an older server in a cached base image cannot load it. So the digest fixes the
# base only: every build takes the newest 17.x and PostGIS 3.x. CI prints the versions it got.
RUN apt-get update \
    && apt-get install -y --no-install-recommends postgresql-17 postgresql-17-postgis-3 \
    && rm -rf /var/lib/apt/lists/*
# The test projects run in any order, and only one of them creates the extension itself.
RUN echo 'CREATE EXTENSION IF NOT EXISTS postgis;' > /docker-entrypoint-initdb.d/postgis.sql
