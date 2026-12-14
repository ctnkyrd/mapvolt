#!/usr/bin/env bash
# Fills the formula with the version and the checksums of a release, and prints it.
#
# Usage: packaging/homebrew/render-formula.sh <version> <SHA256SUMS>
# The file SHA256SUMS is the one of the release (lines "<hash>  mapvolt-<version>-<rid>.tar.gz").
set -euo pipefail

version=${1:?Usage: render-formula.sh <version> <SHA256SUMS>}
sums=${2:?Usage: render-formula.sh <version> <SHA256SUMS>}
[[ "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] ||
  { echo "The version '${version}' is not like 0.1.0 or 0.1.0-alpha.2." >&2; exit 2; }

formula="$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)/mapvolt.rb"
text="$(sed "s/^  version \".*\"$/  version \"${version}\"/" "${formula}")"
for rid in osx-arm64 osx-x64 linux-arm64 linux-x64; do
  hash="$(awk -v name="mapvolt-${version}-${rid}.tar.gz" '$2 == name { print $1 }' "${sums}")"
  [[ "${hash}" =~ ^[0-9a-f]{64}$ ]] || { echo "${sums} has no checksum for mapvolt-${version}-${rid}.tar.gz." >&2; exit 1; }
  token="REPLACE_WITH_SHA256_OF_$(tr 'a-z-' 'A-Z_' <<<"${rid}")"
  text="${text//${token}/${hash}}"
done
if grep -q REPLACE_WITH <<<"${text}"; then echo "A checksum was not filled in." >&2; exit 1; fi
printf '%s\n' "${text}"
