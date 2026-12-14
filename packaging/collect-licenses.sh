#!/usr/bin/env bash
# Copies the licence files of the packages that a publish folder holds, so that a build carries the texts that the
# licences ask for. It reads mapvolt.deps.json of the folder, which lists every package and every runtime pack that
# was published, and takes LICENSE* and THIRD-PARTY-NOTICES* from the NuGet folder of each.
#
# Usage: packaging/collect-licenses.sh <publish-folder> <nuget-packages-folder> <output-folder>
# A package without a LICENSE* file is covered by the text packaging/licenses/<package>-<version>.txt, which is kept
# for that version only: when the package moves to a new version, someone must read its licence again and rename the
# file. The script stops when it finds no package, when a file that it copies is empty, when a package has no licence
# text, and when the stored text is for another version.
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
stale=()
packages=0
while read -r id version; do
  folder="${nuget}/$(tr 'A-Z' 'a-z' <<<"${id}")/${version}"
  [[ -d "${folder}" ]] || { echo "The package ${id} ${version} is not in ${nuget}." >&2; exit 1; }
  packages=$((packages + 1))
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
    if [[ -f "${here}/licenses/${id}-${version}.txt" ]]; then
      mkdir -p "${out}/${id}-${version}"
      cp "${here}/licenses/${id}-${version}.txt" "${out}/${id}-${version}/LICENSE.txt"
    elif compgen -G "${here}/licenses/${id}-*.txt" >/dev/null; then
      stale+=("${id} ${version} (the stored text is $(basename -a "${here}"/licenses/"${id}"-*.txt | paste -sd, -))")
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

if [[ ${packages} -eq 0 ]]; then
  echo "${publish}/mapvolt.deps.json lists no package, so no licence text can be collected. Is it the deps file of a published Mapvolt?" >&2
  exit 1
fi
if [[ ${#stale[@]} -gt 0 ]]; then
  printf 'The stored licence text is for another version: %s\n' "${stale[@]}" >&2
  echo "Read the licence of the published version. If it is the same text, rename the file in packaging/licenses/ to <package>-<version>.txt. If not, replace the text." >&2
  exit 1
fi
if [[ ${#missing[@]} -gt 0 ]]; then
  printf 'No licence file for: %s\n' "${missing[@]}" >&2
  echo "Add the text as packaging/licenses/<package>-<version>.txt." >&2
  exit 1
fi
# A licence file with nothing in it (or only blanks) satisfies no licence.
empty=()
while IFS= read -r file; do
  grep -q '[^[:space:]]' "${file}" || empty+=("${file}")
done < <(find "${out}" -type f | sort)
if [[ ${#empty[@]} -gt 0 ]]; then
  printf 'An empty licence file: %s\n' "${empty[@]}" >&2
  echo "Look at that package in the NuGet folder, or replace the text in packaging/licenses/." >&2
  exit 1
fi
echo "Licence files of ${packages} packages are in ${out}."
