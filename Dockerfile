# Build:  docker buildx build --platform linux/amd64,linux/arm64 -t mapvolt .
# Run:    docker run --rm -p 127.0.0.1:8080:8080 -v ./mapvolt.yaml:/etc/mapvolt/mapvolt.yaml:ro \
#           -e CITY_DB="Host=...;Username=...;Password=..." mapvolt serve --config /etc/mapvolt/mapvolt.yaml

# Both images are pinned by tag and by digest of the multi-architecture index, so a build today and a build next
# year use the same bytes. To update, change tag and digest together, and run the acceptance tests.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd

# Why this runtime image: "aspnet" holds the ASP.NET Core shared runtime that the host needs. "noble-chiseled" is
# Ubuntu 24.04 cut down to the files that .NET needs: no shell, no package manager, no root login, about 100 MB less
# than the normal image. It has no ICU, which the server does not need (InvariantGlobalization), and no fonts or
# fontconfig, which Skia would look for: the SkiaSharp native library of the "NoDependencies" package carries
# everything it needs, and v0.1 draws shapes only, no text. So the same image runs on amd64 and arm64.
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:2721816bf06e13da5a162a9e3ee759ae475697f75730e25cca647976034896e0

# ---- build: runs on the machine that builds, whatever the target is ----
# The .NET part is compiled once, on the build machine's own architecture, to IL that runs everywhere. Nothing is
# emulated, also not when the target is the other architecture. Only the native Skia library differs per target.
FROM --platform=$BUILDPLATFORM ${SDK_IMAGE} AS build
WORKDIR /src

# Restore first, from the project files and the lock files only, so that a change in a source file does not
# download the packages again. --locked-mode fails if a lock file does not match the projects.
COPY global.json nuget.config Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Mapvolt.Core/Mapvolt.Core.csproj src/Mapvolt.Core/packages.lock.json src/Mapvolt.Core/
COPY src/Mapvolt.Engine/Mapvolt.Engine.csproj src/Mapvolt.Engine/packages.lock.json src/Mapvolt.Engine/
COPY src/Mapvolt.Sources.PostGis/Mapvolt.Sources.PostGis.csproj src/Mapvolt.Sources.PostGis/packages.lock.json src/Mapvolt.Sources.PostGis/
COPY src/Mapvolt.Projection/Mapvolt.Projection.csproj src/Mapvolt.Projection/packages.lock.json src/Mapvolt.Projection/
COPY src/Mapvolt.Render/Mapvolt.Render.csproj src/Mapvolt.Render/packages.lock.json src/Mapvolt.Render/
COPY src/Mapvolt.Overviews/Mapvolt.Overviews.csproj src/Mapvolt.Overviews/packages.lock.json src/Mapvolt.Overviews/
COPY src/Mapvolt.Config/Mapvolt.Config.csproj src/Mapvolt.Config/packages.lock.json src/Mapvolt.Config/
COPY src/Mapvolt.Protocols.Wms/Mapvolt.Protocols.Wms.csproj src/Mapvolt.Protocols.Wms/packages.lock.json src/Mapvolt.Protocols.Wms/
COPY src/Mapvolt.Protocols.Wfs/Mapvolt.Protocols.Wfs.csproj src/Mapvolt.Protocols.Wfs/packages.lock.json src/Mapvolt.Protocols.Wfs/
COPY src/Mapvolt.Host/Mapvolt.Host.csproj src/Mapvolt.Host/packages.lock.json src/Mapvolt.Host/
RUN dotnet restore src/Mapvolt.Host/Mapvolt.Host.csproj --locked-mode

# No runtime identifier and no apphost: a restore for one runtime would not match the lock files, which hold no
# runtime, and an apphost would be a program for the build machine. The image starts "dotnet mapvolt.dll".
COPY src/ src/
RUN dotnet publish src/Mapvolt.Host/Mapvolt.Host.csproj \
      --configuration Release --no-restore -p:UseAppHost=false -p:ContinuousIntegrationBuild=true \
      --output /out

# The licence texts of the packages that the program holds (Skia, Npgsql, YamlDotNet and the others). The .NET runtime
# is in the base image, which carries its own text in /usr/share/dotnet.
COPY packaging/collect-licenses.sh packaging/collect-licenses.sh
COPY packaging/licenses/ packaging/licenses/
RUN packaging/collect-licenses.sh /out "${NUGET_PACKAGES:-${HOME}/.nuget/packages}" /out/licenses

# ---- natives: keeps the Skia library of the target and drops the others ----
FROM --platform=$BUILDPLATFORM ${SDK_IMAGE} AS app
ARG TARGETARCH
COPY --from=build /out /app
RUN set -eu; \
    case "$TARGETARCH" in \
      amd64) rid=linux-x64 ;; \
      arm64) rid=linux-arm64 ;; \
      *) echo "Unsupported target architecture '$TARGETARCH'. Use linux/amd64 or linux/arm64." >&2; exit 1 ;; \
    esac; \
    test -d "/app/runtimes/$rid/native"; \
    find /app/runtimes -mindepth 1 -maxdepth 1 ! -name "$rid" -exec rm -rf {} +; \
    find /app -name '*.pdb' -delete; \
    find /app/licenses -mindepth 1 -maxdepth 1 -name 'SkiaSharp.NativeAssets.*' ! -name 'SkiaSharp.NativeAssets.Linux.*' \
      -exec rm -rf {} +; \
    mkdir /data

# ---- the image ----
FROM ${RUNTIME_IMAGE} AS final

# Labels that never change. "source" also links the image to this repository on GitHub, which lets the release workflow
# publish it with its own token. The release adds version, revision and created (--label), because only it knows them.
LABEL org.opencontainers.image.title="Mapvolt" \
      org.opencontainers.image.description="Map server for PostGIS, with WMS" \
      org.opencontainers.image.source="https://github.com/ctnkyrd/mapvolt" \
      org.opencontainers.image.licenses="Apache-2.0"
COPY --from=app /app/ /app/
COPY LICENSE NOTICE THIRD-PARTY-NOTICES.md /app/
# The data directory of the revisions. A new volume that is mounted here gets the owner and the rights of this folder.
COPY --from=app --chown=$APP_UID:$APP_UID --chmod=700 /data/ /var/lib/mapvolt/
# WORKDIR comes after the COPY on purpose. It creates /app for the user of the base image if the folder is not there, and
# the program could then replace its own files. Now /app belongs to root and the process of the image cannot write to it.
WORKDIR /app

# The image listens on all addresses, because a container is reached from outside by definition. A bare start
# outside a container listens on 127.0.0.1 only (a public layer needs no key, so for it the address is the only guard).
# To change the port, set MAPVOLT_LISTEN (and publish that port). Do not pass --listen: the health check below
# reads the variable and would ask the wrong port.
ENV MAPVOLT_LISTEN=0.0.0.0:8080
# The base image also sets ASPNETCORE_HTTP_PORTS=8080. The program uses MAPVOLT_LISTEN only, so that one is emptied,
# or the framework would warn at every start that the two disagree.
ENV ASPNETCORE_HTTP_PORTS=
EXPOSE 8080

# Memory: the runtime configuration of the program (mapvolt.runtimeconfig.json) holds the two settings that decide
# the memory, so they apply to a start outside a container as well:
#  - HeapHardLimitPercent=40: the managed heap, which holds small objects only, may use 40% of the container limit.
#    The native budget (pictures, rows, encoded answers) is another 40% and reads this value to find the size of the
#    container. The last 20% are left to the runtime, Skia and the stacks (section 8 of the specification).
#  - Workstation, non-concurrent GC: Server GC keeps one heap per core and memory that the picture budget needs.
# So no DOTNET_gc* variable is set here. Set the memory of the container with --memory.
#
# The C library (glibc) is different: it reads its settings before the program starts, so they must stand here. It
# keeps one area of memory for nearly every thread and gives freed blocks back only from the end of an area. The
# native budget counted such blocks as free while they still filled the container: 110 MB in use, 480 MB resident,
# and a container of 512 MiB was killed after 12 seconds of load [measured].
#  - MALLOC_MMAP_THRESHOLD_: blocks from 32 KB up come from the system one by one and go back to it when they are
#    freed. 32 KB is the size of the most frequent block, the sorted items of 1,024 rows. With 128 KB, the usual
#    value, the container was still killed.
#  - MALLOC_TRIM_THRESHOLD_: an area may keep 1 MB at its end, so that small blocks stay fast.
# Do not limit the number of areas instead (MALLOC_ARENA_MAX=2): that cost 25% of the maps per second [measured].
# The underscore at the end belongs to the names. A start outside this image needs the same two variables.
ENV MALLOC_MMAP_THRESHOLD_=32768 MALLOC_TRIM_THRESHOLD_=1048576

# The image runs as the user "app" of the base image (numeric, so that Kubernetes can check "runAsNonRoot").
USER $APP_UID

# The image has no shell and no curl, so the check is a command of the program: "mapvolt health" asks /health/live.
# It asks "live", not "ready": a server whose database is away is healthy, and nobody shall restart it.
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
  CMD ["dotnet", "/app/mapvolt.dll", "health"]

ENTRYPOINT ["dotnet", "/app/mapvolt.dll"]
CMD ["serve"]
