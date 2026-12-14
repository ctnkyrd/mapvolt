#!/usr/bin/env bash
# Unpacks a release archive on this machine and checks it the way a user meets it: the files are there, the
# program starts, answers GetCapabilities and draws one map, and it stops when asked.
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

for file in mapvolt README.txt LICENSE NOTICE THIRD-PARTY-NOTICES.md lib/mapvolt lib/mapvolt.dll; do
  [[ -f "${dir}/${file}" ]] || { echo "The archive lacks ${file}." >&2; exit 1; }
done
[[ -x "${dir}/mapvolt" && -x "${dir}/lib/mapvolt" ]] || { echo "mapvolt and lib/mapvolt must be executable." >&2; exit 1; }
if find "${dir}" -name '*.pdb' | grep -q .; then echo "The archive holds debug files." >&2; exit 1; fi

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
