#!/usr/bin/env bash
# Checks that a licenses folder (the output of collect-licenses.sh) is really there: it is not empty, and for each
# prefix that is given there is a folder "<prefix>*" that holds at least one file with text in it.
#
# Usage: packaging/check-licenses.sh <licenses-folder> <prefix>...
# For example: check-licenses.sh licenses Npgsql- YamlDotNet- SkiaSharp.NativeAssets. Microsoft.NETCore.App.Runtime.
set -euo pipefail

if [[ $# -lt 2 ]]; then
  echo "Usage: check-licenses.sh <licenses-folder> <prefix>..." >&2
  exit 2
fi
folder=$1
shift
[[ -d "${folder}" ]] || { echo "The folder of licence texts '${folder}' is missing." >&2; exit 1; }
[[ -n "$(find "${folder}" -mindepth 1 -type f | head -n 1)" ]] ||
  { echo "The folder of licence texts '${folder}' holds no file." >&2; exit 1; }

for prefix in "$@"; do
  found=0
  for dir in "${folder}/${prefix}"*/; do
    [[ -d "${dir}" ]] || continue
    while IFS= read -r file; do
      if grep -q '[^[:space:]]' "${file}"; then found=1; break; fi
    done < <(find "${dir}" -type f)
    [[ ${found} -eq 1 ]] && break
  done
  [[ ${found} -eq 1 ]] ||
    { echo "No licence text of '${prefix}*' in '${folder}'. Run collect-licenses.sh again, and check the output." >&2; exit 1; }
done
echo "Licence texts: ok ($(find "${folder}" -mindepth 1 -maxdepth 1 -type d | wc -l | tr -d ' ') packages, $*)"
