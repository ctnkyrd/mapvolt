#!/usr/bin/env bash
# Asks a running Mapvolt for what a user needs first: it is ready, it describes itself (GetCapabilities), and it
# draws one map. Nothing is started or stopped here, so the same check serves an archive and an image.
#
# Usage: packaging/check-server.sh <base-url>        for example http://127.0.0.1:8080
# The server must have the layer "compass" of the test database (tests/database/seed.sql).
set -euo pipefail

base=${1:?Usage: check-server.sh <base-url>}
work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

for _ in $(seq 1 60); do
  curl --silent --fail "${base}/health/ready" >/dev/null && break
  sleep 1
done
curl --silent --fail --show-error "${base}/health/ready" >/dev/null ||
  { echo "The server at ${base} was not ready within 60 seconds." >&2; exit 1; }

curl --silent --fail --show-error --output "${work}/caps.xml" \
  "${base}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities"
python3 -I - "${work}/caps.xml" <<'CHECK'
import sys
text = open(sys.argv[1], encoding="utf-8").read()
for needle in ("WMS_Capabilities", "<Name>compass</Name>"):
    assert needle in text, f"GetCapabilities does not contain {needle}"
CHECK
echo "GetCapabilities: ok"

type="$(curl --silent --fail --show-error --output "${work}/map.png" --write-out '%{content_type}' \
  "${base}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=compass&STYLES=&CRS=EPSG:3857&BBOX=3600000,4800000,3600256,4800256&WIDTH=256&HEIGHT=256&FORMAT=image/png")"
[[ "${type}" == "image/png" ]] || { echo "GetMap answered '${type}', not image/png." >&2; exit 1; }
# A PNG of 256 x 256 pixels that is not empty: its pixel data holds more than one value.
python3 -I - "${work}/map.png" <<'CHECK'
import struct, sys, zlib
data = open(sys.argv[1], "rb").read()
assert data[:8] == b"\x89PNG\r\n\x1a\n", "not a PNG"
assert struct.unpack(">II", data[16:24]) == (256, 256), "not 256 x 256"
pixels, at = b"", 8
while at < len(data):
    size, kind = struct.unpack(">I4s", data[at:at + 8])
    if kind == b"IDAT":
        pixels += data[at + 8:at + 8 + size]
    at += 12 + size
assert len(set(zlib.decompress(pixels))) > 3, "the map is empty"
CHECK
echo "GetMap: ok (256 x 256 PNG, not empty)"
