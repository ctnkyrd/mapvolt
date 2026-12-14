#!/usr/bin/env bash
# Copies the licence files of the packages that a publish folder holds, so that a build carries the texts that the
# licences ask for. It reads mapvolt.deps.json of the folder, which lists every package and every runtime pack that
# was published, and takes LICENSE* and THIRD-PARTY-NOTICES* from the NuGet folder of each.
#
# Usage: packaging/collect-licenses.sh <publish-folder> <nuget-packages-folder> <output-folder>
# A package without a LICENSE* file is covered by packaging/licenses/<package>.txt, or the script stops.
set -euo pipefail

if [[ $# -ne 3 ]]; then
  echo "Usage: collect-licenses.sh <publish-folder> <nuget-packages-folder> <output-folder>" >&2
  exit 2
fi
publish=$1 nuget=$2 out=$3
[[ -f "${publish}/mapvolt.deps.json" ]] || { echo "${publish}/mapvolt.deps.json is missing." >&2; exit 2; }
[[ -d "${nuget}" ]] || { echo "The NuGet folder '${nuget}' does not exist." >&2; exit 2; }
here="$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"

mkdir -p "${out}"
missing=()
while read -r id version; do
  folder="${nuget}/$(tr 'A-Z' 'a-z' <<<"${id}")/${version}"
  [[ -d "${folder}" ]] || { echo "The package ${id} ${version} is not in ${nuget}." >&2; exit 1; }
  # Every file of the package that is a licence or a notice. A package that has notices but no file called LICENSE*
  # (System.IO.Hashing) is covered by our text as well, because a notice file is not the licence of the package.
  has_license=0
  while IFS= read -r file; do
    mkdir -p "${out}/${id}-${version}"
    cp "${file}" "${out}/${id}-${version}/"
    [[ "$(basename "${file}")" == [Ll][Ii][Cc][Ee][Nn][Ss][Ee]* ]] && has_license=1
  done < <(find "${folder}" -maxdepth 1 -type f \( -iname 'LICENSE*' -o -iname 'THIRD-PARTY-NOTICES*' \) | sort)
  if [[ ${has_license} -eq 0 ]]; then
    # The licence of this package is named in its nuspec only. The repository holds the text.
    if [[ -f "${here}/licenses/${id}.txt" ]]; then
      mkdir -p "${out}/${id}-${version}"
      cp "${here}/licenses/${id}.txt" "${out}/${id}-${version}/LICENSE.txt"
    else
      missing+=("${id} ${version}")
    fi
  fi
done < <(awk '
  /^  "libraries": \{/ { inside = 1; next }
  inside && /^  \}/ { inside = 0 }
  inside && /^    "[^"]+\/[^"]+": \{/ { key = $1; gsub(/[":]/, "", key) }
  inside && /"type": "(package|runtimepack)"/ {
    sub(/^runtimepack\./, "", key); n = split(key, parts, "/"); print parts[1], parts[2]
  }' "${publish}/mapvolt.deps.json")

if [[ ${#missing[@]} -gt 0 ]]; then
  printf 'No licence file for: %s\n' "${missing[@]}" >&2
  echo "Add the text as packaging/licenses/<package>.txt." >&2
  exit 1
fi
echo "Licence files of $(find "${out}" -mindepth 1 -maxdepth 1 -type d | wc -l | tr -d ' ') packages are in ${out}."
