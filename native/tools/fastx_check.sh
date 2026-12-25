#!/bin/bash
# fastx_check.sh CLIENT_DIR : part of every client release that adds or changes models (.jcs). Read-only, a few seconds.
# Prints FASTX-OK, or FASTX-NEW and the models our fast reader does not know yet. FASTX-NEW never stops a client release: players see
# the right models, they only load slowly (a stall when many arrive). Then run fastx_rebuild.sh and put the list in the next Native build.
set -euo pipefail; C="$(cd "${1:?client folder}" && pwd)"; cd "$(dirname "$0")"; T="$(mktemp -d)"; trap 'rm -rf "$T"' EXIT
cc -O2 -o "$T/count" fastx_count.c; "$T/count" "$C" fastx_slow.txt > "$T/all"; tail -1 "$T/all"; n=$(grep -c '^N ' "$T/all" || true)
[ "$n" = 0 ] && { echo "FASTX-OK"; exit 0; }; grep '^N ' "$T/all" | cut -d' ' -f3- | head -20; echo "FASTX-NEW $n: run native/exe-port/tools/fastx_rebuild.sh before the next Native build"
