#!/bin/bash
# fastx_rebuild.sh CLIENT_DIR WORK_DIR : makes host/fastx_ok.h (models our fast reader may load) and tools/fastx_slow.txt again.
# About 5 minutes. Loads every model of the client with Microsoft's loader and with ours inside gwplay and lists only those whose every
# buffer is byte for byte the same (host/d3dx_check.h). No server, no login, no window, no sound. Reads CLIENT_DIR through a clone in
# WORK_DIR (new folder on the same disk, removed at the end except the reports). Then: read the git diff, commit, build Native.
set -euo pipefail; C="$(cd "${1:?client folder}" && pwd)"; W="${2:?new work folder}"; [ ! -e "$W" ] || { echo "$W exists"; exit 1; }
cd "$(dirname "$0")/.."; ./build-app.sh | tail -1; mkdir -p "$W/run"; W="$(cd "$W" && pwd)"; cp -Rc "$C" "$W/Client"; cp build/gwplay "$W/gwplay"
# the four base bodies stop the check (they need the game around them): always Microsoft's loader
(cd "$W/Client" && find . -iname '*.jcs' | grep -vi '/base/\(fe\)\{0,1\}male\.jcs$' | sort) > "$W/all.txt"; n=$(wc -l < "$W/all.txt")
split -l 4100 "$W/all.txt" "$W/part."    # one run of everything needs more memory than the game has
printf 'client=%s\nserver=127.0.0.1\nport=1\nsound=0\navatar=2\nwinw=1280\nwinh=720\n' "$W/Client" > "$W/settings.ini"
for p in "$W"/part.??; do r="$W/report.${p##*.}"; printf '500 pace front\n' > "$W/test.script"
  env GW_NATIVE_SUPPORT="$W" GW_SYNC=0 GW_APP_TEST="$W/test.script" GW_RENDERER=metal GW_LAYER_SNAP=1 GW_HOSTD3DX=trace GW_XCHECK="$p" GW_XCHECK_OUT="$r" nice -n 10 "$W/gwplay" --settings "$W/settings.ini" > "$W/out.txt" 2>&1 & P=$!
  for i in $(seq 900); do kill -0 $P 2>/dev/null || break; sleep 1; done; if kill $P 2>/dev/null; then echo "STOP: the check hangs (${p##*/})"; exit 1; fi; wait $P 2>/dev/null || true
  grep -q "^DONE $(grep -c . "$p") files" "$r" || { echo "STOP: the check did not finish ${p##*/}: $(tail -1 "$r" | cut -c1-200)"; grep -a FATAL "$W/run/gwhost.log" | head -2; exit 1; }; tail -1 "$r"; done
python3 -I tools/fastx_list.py "$W"/report.?? > "$W/ok.h"; [ "$(wc -c < "$W/ok.h")" -gt 1000 ] || { echo "STOP: empty list"; exit 1; }; cp "$W/ok.h" host/fastx_ok.h
cc -O2 -o "$W/count" tools/fastx_count.c; { echo "# contents that stay with Microsoft's loader; made by tools/fastx_rebuild.sh, do not edit"; "$W/count" "$C" | awk '$1=="N"{print $2}' | sort -u; } > "$W/slow.txt"; cp "$W/slow.txt" tools/fastx_slow.txt
rm -rf "$W/Client" "$W/gwplay" "$W/part."??; echo "$n models checked"; bash tools/fastx_check.sh "$C"; git diff --stat -- host/fastx_ok.h tools/fastx_slow.txt
