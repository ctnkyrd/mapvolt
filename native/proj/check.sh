#!/usr/bin/env bash
# Checks a library that build.sh made. It loads the library, so it runs on a machine of the same kind.
# Usage: check.sh <rid> <output folder of build.sh>
set -euo pipefail
[[ $# -eq 2 ]] || { echo "Usage: check.sh <rid> <folder>" >&2; exit 2; }
here="$(CDPATH= cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
prop() { sed -n "s#^ *<$1>\(.*\)</$1>\$#\1#p" "${here}/Proj.props"; }
fail() { echo "check.sh: $*" >&2; exit 1; }
rid=$1 folder="$(cd "$2" && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT
if [[ "${rid}" == linux-* ]]; then
  library="${folder}/libmapvolt_proj.so"
  [[ "${rid}" == linux-x64 ]] && machine="X86-64" || machine="AArch64"
  readelf -hdlW "${library}" > "${work}/elf"
  grep -q "Machine:.*${machine}" "${work}/elf" || fail "wrong processor"
  if grep -E 'RPATH|RUNPATH|TEXTREL' "${work}/elf"; then fail "a search path or a text relocation"; fi
  grep -q 'BIND_NOW' "${work}/elf" || fail "not linked with -z now"
  grep -q 'GNU_RELRO' "${work}/elf" || fail "no RELRO"
  if grep -E 'GNU_STACK.*RWE' "${work}/elf"; then fail "the stack is executable"; fi
  sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p' "${work}/elf" > "${work}/needed"
  system='^(libc\.so\.6|libm\.so\.6|libdl\.so\.2|libpthread\.so\.0|ld-linux-x86-64\.so\.2|ld-linux-aarch64\.so\.1)$'
  objdump -T "${library}" | grep -oE 'GLIBC_[0-9.]+' | sort -uV > "${work}/glibc"
  [[ -s "${work}/glibc" && "$( (cat "${work}/glibc"; echo GLIBC_2.27) | sort -V | tail -n 1)" == "GLIBC_2.27" ]] || fail "needs $(tail -n 1 "${work}/glibc")"
  nm -D --defined-only "${library}" | awk '{print $3}' > "${work}/exports"
else
  library="${folder}/libmapvolt_proj.dylib"
  [[ "${rid}" == osx-x64 ]] && machine=x86_64 || machine=arm64
  [[ "$(lipo -archs "${library}")" == "${machine}" ]] || fail "wrong processor"
  otool -l "${library}" > "${work}/commands"
  if grep -A2 'LC_RPATH' "${work}/commands"; then fail "a search path"; fi
  grep -qE '^ *minos 12\.0$' "${work}/commands" || fail "not built for macOS 12.0"
  codesign --verify --strict "${library}" || fail "the signature is broken"
  # The first line is the file, the second one its own name.
  otool -L "${library}" | sed -n '3,$s/^[[:space:]]*\([^ ]*\) .*/\1/p' > "${work}/needed"
  system='^/usr/lib/(libSystem\.B|libc\+\+\.1)\.dylib$'
  nm -gU "${library}" | awk '{print $3}' | sed 's/^_//' > "${work}/exports"
fi
[[ -s "${work}/needed" ]] || fail "the list of needed libraries is empty, so it was not read"
if grep -vE "${system}" "${work}/needed"; then fail "needs a library that is not part of the system"; fi
# Exactly the list: so nothing of SQLite and nothing of the C++ library is visible.
diff <(grep -v '^#' "${here}/exports.txt" | tr -s ' ' '\n' | sort) <(sort "${work}/exports") || fail "other exports than exports.txt"
if grep -aqE '/tmp/mapvolt-proj|/home/runner|/Users/' "${library}"; then fail "holds a path of the build machine"; fi
for text in "$(prop MapvoltSqliteVersion)" THREADSAFE=1 OMIT_LOAD_EXTENSION; do
  grep -aqF "${text}" "${library}" || fail "'${text}' of SQLite is missing"
done
if grep -aqF OMIT_AUTOINIT "${library}"; then fail "SQLite was built with OMIT_AUTOINIT"; fi

# A proj.db with a wrong EPSG:5254 where PROJ_DATA points, and broken libraries where the loader looks first.
mkdir "${work}/data" "${work}/decoys"
/usr/bin/python3 -I "${here}/check.py" decoy "${folder}/proj.db" "${work}/data/proj.db"
for name in libmapvolt_proj.so libmapvolt_proj.so.25 libproj.so.25 libsqlite3.so.0 libstdc++.so.6 libgcc_s.so.1; do
  echo "not a library" > "${work}/decoys/${name}"
done
PROJ_DATA="${work}/data" PROJ_LIB="${work}/data" LD_LIBRARY_PATH="${work}/decoys" \
  /usr/bin/python3 -I "${here}/check.py" run "${library}" "$(prop MapvoltProjVersion)"
echo "check.sh: ${rid} is right."
