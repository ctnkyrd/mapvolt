#!/usr/bin/env bash
# Prints the copyright notices in the source of PROJ, for the file COPYRIGHT.txt in packaging/licenses/proj-<version>/.
# Usage: copyright.sh <unpacked PROJ>            every distinct notice in src/ and include/, without src/apps
#        copyright.sh --origins <unpacked PROJ>  lines that name another origin or licence, to compare with
#                                                COMPONENTS.txt. A search by words can miss one: read new files as well.
# It only reads text and runs nothing from the source.
set -euo pipefail
export LC_ALL=C
origins=0
if [[ "${1:-}" == "--origins" ]]; then origins=1; shift; fi
[[ $# -eq 1 && -d "$1/src/apps" && -d "$1/include/proj" ]] ||
  { echo "Usage: copyright.sh [--origins] <unpacked PROJ>" >&2; exit 2; }
cd -- "$1"
list() { find src include -type f ! -path 'src/apps/*' -print0 | sort -z; }

if [[ ${origins} -eq 1 ]]; then
  words='(^|[^[:alpha:]])(derived|adapted|taken|copied|borrowed|ported|inspired|modified|code) (from|by)'
  words+='|based (up)?on .*(code|procedures)|by permission|licen[sc]ed? (under|:)|under the .*licen[sc]e'
  words+='|distributed under|SPDX-|public domain|disclaims copyright'
  list | xargs -0 grep -nIiE -- "${words}" /dev/null | grep -v 'code FROM ' | sed 's/[[:space:]][[:space:]]*/ /g'
  exit 0
fi

echo "Copyright notices in the source of PROJ, $(basename -- "$PWD")"
echo
echo "Every distinct notice in src/ and include/, without src/apps, which is not in the library. Made by"
echo "native/proj/copyright.sh of the Mapvolt project: word for word, only comment marks and line breaks are gone."
echo "COPYING holds the terms, COMPONENTS.txt the parts with other terms."
echo
# A notice starts at the word Copyright with a year or (c). It ends at an empty line, the next notice or the terms.
# shellcheck disable=SC2016 # the dollars belong to awk
list | xargs -0 awk '
  function flush() { if (notice != "") print notice; notice = "" }
  FNR == 1 { flush() }
  {
    line = $0
    gsub(/\r/, "", line)
    sub(/^[ \t]*(\/\*+|\*+\/|\*+|\/\/+|#+)?[ \t]*/, "", line)
    sub(/[ \t]*(\*+\/)?[ \t]*$/, "", line)
    gsub(/[ \t]+/, " ", line)
  }
  line ~ /Copyright (\([cC]\)|[12][0-9][0-9][0-9])/ { flush(); notice = line; next }
  notice != "" && (line ~ /^[-*=]*$/ || line ~ /^(@|Permission |Licensed under |This program )/) { flush() }
  notice != "" { notice = notice " " line }
  END { flush() }' | sort -u
