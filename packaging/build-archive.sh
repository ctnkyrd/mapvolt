#!/usr/bin/env bash
# Builds one release archive from a publish folder. The same input gives the same bytes.
#
# Usage: packaging/build-archive.sh <publish-folder> <runtime-identifier> <version> <output-folder> [<licenses-folder>]
#   MAPVOLT_EPOCH  seconds since 1970 that every file gets as its time (the time of the commit)
#
# Needs GNU tar and gzip. The archive holds one folder, mapvolt-<version>-<rid>/, with the start script, the
# documents, licenses/ (the folder from collect-licenses.sh, if given), and lib/ with the program. Debug files
# (*.pdb) stay out, as in the image.
set -euo pipefail

if [[ $# -lt 4 || $# -gt 5 ]]; then
  echo "Usage: build-archive.sh <publish-folder> <runtime-identifier> <version> <output-folder> [<licenses-folder>]" >&2
  exit 2
fi
publish=$1 rid=$2 version=$3 out=$4 licenses=${5:-}
epoch=${MAPVOLT_EPOCH:?Set MAPVOLT_EPOCH to the time of the commit, in seconds since 1970.}

[[ "${rid}" =~ ^(linux-x64|linux-arm64|osx-x64|osx-arm64)$ ]] ||
  { echo "Unknown runtime identifier '${rid}'. Use linux-x64, linux-arm64, osx-x64 or osx-arm64." >&2; exit 2; }
[[ "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] ||
  { echo "The version '${version}' is not like 0.1.0 or 0.1.0-alpha.2." >&2; exit 2; }
[[ "${epoch}" =~ ^[0-9]+$ ]] || { echo "MAPVOLT_EPOCH '${epoch}' is not a number." >&2; exit 2; }
[[ -f "${publish}/mapvolt" && -f "${publish}/mapvolt.dll" ]] ||
  { echo "'${publish}' is not a publish folder of Mapvolt: mapvolt and mapvolt.dll are missing." >&2; exit 2; }
tar --version | grep -q 'GNU tar' || { echo "GNU tar is needed (on macOS: gtar)." >&2; exit 2; }

root="$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
name="mapvolt-${version}-${rid}"
stage="$(mktemp -d)"
trap 'rm -rf "${stage}"' EXIT

mkdir -p "${stage}/${name}/lib" "${out}"
cp -R "${publish}/." "${stage}/${name}/lib/"
find "${stage}/${name}/lib" -name '*.pdb' -delete
cp "${root}/packaging/mapvolt" "${root}/packaging/README.txt" "${root}/LICENSE" "${root}/NOTICE" \
  "${root}/THIRD-PARTY-NOTICES.md" "${stage}/${name}/"
if [[ -n "${licenses}" ]]; then
  [[ -d "${licenses}" ]] || { echo "The licenses folder '${licenses}' does not exist." >&2; exit 2; }
  cp -R "${licenses}" "${stage}/${name}/licenses"
fi

# Reproducible: modes do not depend on the umask of the machine, files are sorted, owner and time are fixed,
# and gzip writes no name and no time.
chmod -R u=rwX,go=rX "${stage}/${name}"
tar --create --file - --directory "${stage}" --sort=name --mtime="@${epoch}" \
  --owner=0 --group=0 --numeric-owner --format=gnu "${name}" |
  gzip --no-name --best > "${out}/${name}.tar.gz"
echo "${out}/${name}.tar.gz"
