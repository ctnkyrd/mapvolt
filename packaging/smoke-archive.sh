#!/usr/bin/env bash
# Unpacks a release archive on this machine and checks it the way a user meets it: the files are there, the
# program is built for the processor that its name says and runs as such, it starts, answers GetCapabilities and
# draws one map, and it stops when asked.
#
# Usage: packaging/smoke-archive.sh <archive.tar.gz> <version>
#   CITY_DB  connection string of the test database (tests/database/seed.sql)
#   PORT     port on 127.0.0.1, default 18080
set -euo pipefail

archive=${1:?Usage: smoke-archive.sh <archive.tar.gz> <version>}
version=${2:?Usage: smoke-archive.sh <archive.tar.gz> <version>}
: "${CITY_DB:?Set CITY_DB to the connection string of the test database.}"
port=${PORT:-18080}
here="$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

work="$(mktemp -d)"
pid=""
cleanup() {
  [[ -z "${pid}" ]] || kill "${pid}" 2>/dev/null || true
  rm -rf "${work}"
}
trap cleanup EXIT

mkdir "${work}/unpacked"
tar -xzf "${archive}" -C "${work}/unpacked"
dirs=("${work}/unpacked"/*)
[[ ${#dirs[@]} -eq 1 && -d "${dirs[0]}" ]] || { echo "The archive must hold exactly one folder." >&2; exit 1; }
dir=${dirs[0]}
echo "Folder: $(basename "${dir}")"

# The runtime identifier is the end of the name of the archive: mapvolt-<version>-<rid>.tar.gz
rid=$(basename "${archive}" .tar.gz)
rid=${rid#"mapvolt-${version}-"}
case ${rid} in
  linux-x64 | linux-arm64 | osx-x64 | osx-arm64) ;;
  *) echo "The name of the archive '$(basename "${archive}")' is not mapvolt-${version}-<rid>.tar.gz with linux-x64, linux-arm64, osx-x64 or osx-arm64." >&2; exit 1 ;;
esac
[[ "$(basename "${dir}")" == "mapvolt-${version}-${rid}" ]] ||
  { echo "The folder '$(basename "${dir}")' in the archive is not mapvolt-${version}-${rid}." >&2; exit 1; }
case ${rid} in
  *-x64) want=x86_64 ;;
  *) want=arm64 ;; # also what the processor of a Linux machine calls itself below
esac

for file in mapvolt README.txt LICENSE NOTICE THIRD-PARTY-NOTICES.md lib/mapvolt lib/mapvolt.dll; do
  [[ -f "${dir}/${file}" ]] || { echo "The archive lacks ${file}." >&2; exit 1; }
done
[[ -x "${dir}/mapvolt" && -x "${dir}/lib/mapvolt" ]] || { echo "mapvolt and lib/mapvolt must be executable." >&2; exit 1; }
if find "${dir}" -name '*.pdb' | grep -q .; then echo "The archive holds debug files." >&2; exit 1; fi

# The licence texts: the folder is there, and holds the runtime, Skia, Npgsql and YamlDotNet.
"${here}/check-licenses.sh" "${dir}/licenses" Microsoft.NETCore.App.Runtime. Microsoft.AspNetCore.App.Runtime. \
  SkiaSharp.NativeAssets. Npgsql- YamlDotNet-

# The processor. The file must be built for the rid of the archive, and the program that runs must be of that kind too:
# the test must not run the wrong file, and the x64 file on a Mac with Apple silicon runs under Rosetta (translated).
if [[ "${rid}" == linux-* ]]; then
  # The ELF header: byte 18 is the processor, 0x3e for x86-64 and 0xb7 for arm64.
  machine="$(od -An -tx1 -j18 -N1 "${dir}/lib/mapvolt" | tr -d ' ')"
  case ${machine} in 3e) has=x86_64 ;; b7) has=arm64 ;; *) has="unknown (${machine})" ;; esac
  host=$(uname -m)
  [[ "${host}" == aarch64 ]] && host=arm64
else
  has="$(lipo -archs "${dir}/lib/mapvolt")"
  if [[ "$(sysctl -n hw.optional.arm64 2>/dev/null || echo 0)" == 1 ]]; then host=arm64; else host=x86_64; fi
fi
[[ "${has}" == "${want}" ]] ||
  { echo "lib/mapvolt of the archive for ${rid} is built for '${has}', not for ${want}." >&2; exit 1; }
if [[ "${host}" != "${want}" && ! ( "${rid}" == osx-x64 && "${host}" == arm64 ) ]]; then
  echo "This machine is ${host}, and the archive is for ${rid}: the test would not run it as it is meant to run." >&2
  exit 1
fi
echo "Processor: lib/mapvolt is ${has}, the machine is ${host}"

# A link, as Homebrew and a user make it, must find the program.
ln -s "${dir}/mapvolt" "${work}/link"
[[ "$("${work}/link" --version)" == "mapvolt ${version}" ]] ||
  { echo "'mapvolt --version' says '$("${work}/link" --version)', not 'mapvolt ${version}'." >&2; exit 1; }
echo "Version: mapvolt ${version}"

if [[ "$(uname -s)" == Darwin ]]; then
  # Apple silicon kills a program without a valid signature. The signature of the start of lib/mapvolt is ad hoc.
  codesign --verify --strict "${dir}/lib/mapvolt"
  echo "Signature: $(codesign --display --verbose=2 "${dir}/lib/mapvolt" 2>&1 | grep -E '^Signature=')"
fi

cat > "${work}/mapvolt.yaml" <<'DOCUMENT'
version: 1
sources:
  city: { type: postgis, connection: "env:CITY_DB" }
layers:
  compass: { source: city, table: mapvolt_acceptance.compass }
DOCUMENT

MAPVOLT_LISTEN="127.0.0.1:${port}" "${work}/link" serve --config "${work}/mapvolt.yaml" >"${work}/server.log" 2>&1 &
pid=$!

if ! "${here}/check-server.sh" "http://127.0.0.1:${port}"; then
  echo "The server log:" >&2
  cat "${work}/server.log" >&2
  exit 1
fi

# The running program, not only the file: on a Mac with Apple silicon the flag 0x20000 of the process (P_TRANSLATED)
# means that it runs under Rosetta, so it is an x64 program.
if [[ "${rid}" == osx-* ]]; then
  flags="$(ps -o flags= -p "${pid}" | tr -d ' ')"
  running=${host}
  if [[ "${host}" == arm64 && $(( 0x${flags:-0} & 0x20000 )) -ne 0 ]]; then running=x86_64; fi
  [[ "${running}" == "${want}" ]] ||
    { echo "The running program is ${running} (process flags ${flags}), but the archive ${rid} is for ${want}." >&2; exit 1; }
  echo "Running program: ${running}$([[ "${running}" != "${host}" ]] && echo ' (translated by Rosetta)')"
fi

if [[ "$(uname -s)" == Linux ]]; then
  # The start script, not the user, set the memory variables of the C library.
  tr '\0' '\n' < "/proc/${pid}/environ" | grep -qx 'MALLOC_MMAP_THRESHOLD_=32768'
  tr '\0' '\n' < "/proc/${pid}/environ" | grep -qx 'MALLOC_TRIM_THRESHOLD_=1048576'
  echo "MALLOC_ variables of the process: set by the start script"
fi

kill -TERM "${pid}"
status=0
wait "${pid}" || status=$?
pid=""
[[ ${status} -eq 0 ]] || { echo "The server stopped with exit code ${status} after SIGTERM." >&2; cat "${work}/server.log" >&2; exit 1; }
echo "Stop: exit code 0 after SIGTERM"
