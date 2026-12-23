#!/usr/bin/env bash
# Downloads the sources of PROJ and SQLite and checks them. Nothing is unpacked before its checksum is right.
# Usage: fetch.sh <folder>          download, check, and compare PROJ with the commit of its git tag
#        fetch.sh --check <folder>  only check the files that are there, without network
set -euo pipefail
here="$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
prop() { sed -n "s#^ *<$1>\(.*\)</$1>\$#\1#p" "${here}/Proj.props"; }
download=1
if [[ "${1:-}" == "--check" ]]; then download=0; shift; fi
[[ $# -eq 1 ]] || { echo "Usage: fetch.sh [--check] <folder>" >&2; exit 2; }
mkdir -p "$1"
cd "$1"
version="$(prop MapvoltProjVersion)" sqlite="$(prop MapvoltSqliteFile)"
proj="proj-${version}.tar.gz"

if [[ ${download} -eq 1 ]]; then
  get() { curl --fail --silent --show-error --location --proto '=https' --proto-redir '=https' --retry 3 --output "$2" "$1"; }
  get "https://download.osgeo.org/proj/${proj}" "${proj}"
  get "https://github.com/OSGeo/PROJ/releases/download/${version}/${proj}" second-host.tar.gz
  cmp "${proj}" second-host.tar.gz || { echo "The two hosts of PROJ have different files." >&2; exit 1; }
  rm second-host.tar.gz
  get "https://www.sqlite.org/${sqlite}" "${sqlite##*/}"
fi
python3 -I - "sha256:$(prop MapvoltProjSha256):${proj}" "sha3_256:$(prop MapvoltSqliteSha3):${sqlite##*/}" \
  "sha256:$(prop MapvoltSqliteSha256):${sqlite##*/}" <<'PY'
import hashlib, sys
for name, expected, path in (item.split(":") for item in sys.argv[1:]):
    found = hashlib.new(name, open(path, "rb").read()).hexdigest()
    if len(expected) != 64 or found != expected:
        sys.exit(f"{path}: {name} is {found}, but Proj.props says '{expected}'.")
    print(f"{path}: {name} is right.")
PY
if [[ ${download} -eq 1 ]]; then
  # Git checks every file against the commit. The archive may leave files out, but it may not change or add one.
  work="$(mktemp -d)"
  trap 'rm -rf "${work}"' EXIT
  tar -xzf "${proj}" -C "${work}"
  git init --quiet "${work}/tag"
  tag() { GIT_DIR="${work}/tag/.git" GIT_WORK_TREE="${work}/proj-${version}" git -c core.fileMode=false -c core.autocrlf=false "$@"; }
  tag fetch --quiet --depth 1 https://github.com/OSGeo/PROJ.git "$(prop MapvoltProjCommit)"
  tag read-tree FETCH_HEAD
  cd "${work}/proj-${version}"
  tag update-index -q --refresh > /dev/null || true # reads the files; it also fails for files that were left out
  different="$(tag diff-files --name-status --diff-filter=d; tag ls-files --others)"
  [[ -z "${different}" ]] || { printf 'The archive differs from the git tag:\n%s\n' "${different}" >&2; exit 1; }
  echo "The archive holds only files of the commit $(prop MapvoltProjCommit)."
fi
