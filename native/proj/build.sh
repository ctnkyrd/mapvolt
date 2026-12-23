#!/usr/bin/env bash
# Builds libmapvolt_proj: PROJ with proj.db inside, and SQLite linked in. It compiles without network: in a container
# on Linux, in a sandbox on macOS. The compiler of Linux is pinned with the image, the one of macOS is the installed one.
# Usage: build.sh <linux-x64|linux-arm64|osx-x64|osx-arm64> <folder of fetch.sh> <output folder>
set -euo pipefail
[[ $# -eq 3 ]] || { echo "Usage: build.sh <rid> <sources> <output>" >&2; exit 2; }
here="$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
prop() { sed -n "s#^ *<$1>\(.*\)</$1>\$#\1#p" "${here}/Proj.props"; }
rid=$1
mkdir -p "$3"
sources="$(cd "$2" && pwd)" out="$(cd "$3" && pwd)"

case "${rid}" in
  linux-x64) image="$(prop MapvoltProjImageX64)" ;;
  linux-arm64) image="$(prop MapvoltProjImageArm64)" ;;
  osx-x64) arch=x86_64 ;;
  osx-arm64) arch=arm64 ;;
  *) echo "Unknown system '${rid}'." >&2; exit 2 ;;
esac
# The first call checks the sources and starts this script again where there is no network.
if [[ "${MAPVOLT_PROJ_SEALED:-}" != "1" ]]; then
  "${here}/fetch.sh" --check "${sources}"
  export MAPVOLT_PROJ_SEALED=1
  if [[ "${rid}" == osx-* ]]; then
    exec sandbox-exec -p '(version 1)(allow default)(deny network*)' "${here}/build.sh" "${rid}" "${sources}" "${out}"
  fi
  docker pull --quiet "${image}"
  exec docker run --rm --network none --cap-drop ALL --security-opt no-new-privileges --user "$(id -u):$(id -g)" \
    --env HOME=/tmp --env MAPVOLT_PROJ_SEALED --volume "${here}:/native:ro" --volume "${sources}:/sources:ro" \
    --volume "${out}:/out" "${image}" /native/build.sh "${rid}" /sources /out
fi
if (exec 3<>/dev/tcp/1.1.1.1/443) 2>/dev/null; then echo "There is a network here. Stopped." >&2; exit 1; fi

# What built this file. Nothing pins the tools of macOS, so the run has to say which they were.
{
  cc --version
  cmake --version
  if [[ "${rid}" == osx-* ]]; then sw_vers; echo "SDK $(xcrun --show-sdk-version)"; else echo "${image}"; fi
} | tee "${out}/tools.txt"

# Always the same folder, so that two builds can give the same bytes.
work=/tmp/mapvolt-proj
rm -rf "${work}" && mkdir "${work}" && cd "${work}"
tar -xzf "${sources}/proj-$(prop MapvoltProjVersion).tar.gz"
file="$(basename "$(prop MapvoltSqliteFile)")"
tar -xzf "${sources}/${file}"
proj="${work}/proj-$(prop MapvoltProjVersion)" sqlite="${work}/${file%.tar.gz}"
flags="-fstack-protector-strong -U_FORTIFY_SOURCE -D_FORTIFY_SOURCE=2 -fPIC -ffile-prefix-map=${work}=/src"
if [[ "${rid}" == osx-* ]]; then
  # 12.0 is the oldest system that the native files of .NET 10 are built for.
  target="-arch ${arch} -mmacosx-version-min=12.0"
  system=("-DCMAKE_OSX_ARCHITECTURES=${arch}" -DCMAKE_OSX_DEPLOYMENT_TARGET=12.0)
  grep -v '^#' "${here}/exports.txt" | tr -s ' ' '\n' | sed 's/^/_/' > exports
  # Room in the header, because Homebrew writes a longer name into it.
  link="-Wl,-exported_symbols_list,${work}/exports -Wl,-headerpad_max_install_names -Wl,-x -Wl,-S"
else
  target=""
  system=(-DCMAKE_SKIP_RPATH=ON)
  { echo '{ global:'; grep -v '^#' "${here}/exports.txt" | tr -s ' ' '\n' | sed 's/$/;/'; echo 'local: *; };'; } > exports
  link="-static-libstdc++ -static-libgcc -Wl,-z,relro,-z,now,-z,noexecstack -Wl,--exclude-libs,ALL"
  link+=" -Wl,--version-script=${work}/exports -Wl,-s"
fi
# FORBIDDEN, although the SQLite page of recommended options lists both:
# - THREADSAFE=0: PROJ shares one database handle across the whole process. Without mutexes two threads damage memory.
# - OMIT_AUTOINIT: PROJ does not call sqlite3_initialize itself, so the first call could crash.
options=(-DSQLITE_THREADSAFE=1 -DSQLITE_OMIT_LOAD_EXTENSION -DSQLITE_DQS=0 -DSQLITE_TRUSTED_SCHEMA=0
  -DSQLITE_TEMP_STORE=3 -DSQLITE_DEFAULT_CACHE_SIZE=-500)
# Without quotes on purpose: these are lists of flags.
cc -O2 ${flags} ${target} "${options[@]}" -c "${sqlite}/sqlite3.c" -o sqlite3.o
ar rcs libsqlite3.a sqlite3.o
# PROJ sees only this header. The folder of SQLite also has a file VERSION, and on a disk that does not tell upper from
# lower case, as on macOS, the compiler takes it for the header <version> of C++.
mkdir include
cp "${sqlite}/sqlite3.h" include/
# The program that writes proj.db, for this machine and from the same source, so that no installed one is used.
cc -O2 -DSQLITE_OMIT_LOAD_EXTENSION "${sqlite}/shell.c" "${sqlite}/sqlite3.c" -o sqlite3 -lpthread -lm

cmake -S "${proj}" -B build -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON -DPROJ_OUTPUT_NAME=mapvolt_proj \
  -DENABLE_CURL=OFF -DENABLE_TIFF=OFF -DBUILD_APPS=OFF -DBUILD_TESTING=OFF \
  -DEMBED_RESOURCE_FILES=ON -DUSE_ONLY_EMBEDDED_RESOURCE_FILES=ON -DEMBED_PROJ_DATA_PATH=OFF \
  -DNLOHMANN_JSON_ORIGIN=internal -DEXE_SQLITE3="${work}/sqlite3" \
  -DSQLite3_INCLUDE_DIR="${work}/include" -DSQLite3_LIBRARY="${work}/libsqlite3.a" \
  -DCMAKE_C_FLAGS="${flags}" -DCMAKE_CXX_FLAGS="${flags}" -DCMAKE_SHARED_LINKER_FLAGS="${link}" "${system[@]}"
cmake --build build --target proj --parallel "$(getconf _NPROCESSORS_ONLN)"

if [[ "${rid}" == osx-* ]]; then
  cp -L build/lib/libmapvolt_proj.dylib "${out}/"
  install_name_tool -id @rpath/libmapvolt_proj.dylib "${out}/libmapvolt_proj.dylib"
  # CMake leaves the folder of the build in the library as a place to search for others. It needs none.
  otool -l "${out}/libmapvolt_proj.dylib" | sed -n '/LC_RPATH/,/path/s/^ *path \(.*\) (offset.*/\1/p' | while read -r path; do
    install_name_tool -delete_rpath "${path}" "${out}/libmapvolt_proj.dylib"
  done
  # Signed ad hoc, because Apple silicon loads nothing unsigned.
  codesign --force --sign - --identifier libmapvolt_proj "${out}/libmapvolt_proj.dylib"
else
  cp -L build/lib/libmapvolt_proj.so "${out}/"
fi
cp build/data/proj.db "${out}/" # only for check.sh, it is not published
