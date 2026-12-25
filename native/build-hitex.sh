#!/bin/bash
# build-hitex.sh HITEX_FOLDER [ADDON_FOLDER] : the sharp interface pictures as downloads beside the app (NOT published by this script).
#   dist/hitex/GodsWar-HiTex-<first 12 of sha>.zip   and   hitex.txt ("sha256 bytes name", one line a pack), which build-dist.sh puts in the app.
# Line 1 is the main pack; line 2, if any, a small add-on whose pictures win over the main pack's, so a few changed pictures never mean
# the whole download again. The app's start script fetches each once into ~/Library/Application Support/GodsWar Native/HiTex/<first 12 of
# sha>; app updates leave them alone unless hitex.txt names another. The same folder always gives the same zip.
set -euo pipefail
cd "$(dirname "$0")"; O="$PWD/dist/hitex"; IN=("$(cd "${1:?HiTex folder}" && pwd)"); [ -z "${2:-}" ] || IN+=("$(cd "$2" && pwd)"); rm -rf "$PWD/dist/hitex"; mkdir -p "$O"
for I in "${IN[@]}"; do
python3 -I - "$I" "$O/p.zip" <<'P'
import sys, os, re, zipfile
root, out = sys.argv[1:]; n = 0
with zipfile.ZipFile(out, 'w', zipfile.ZIP_STORED) as z:
    for d, ds, fs in os.walk(root):
        ds.sort()
        for f in sorted(fs):
            r = os.path.relpath(os.path.join(d, f), root)
            if f == '.DS_Store': continue
            if not re.fullmatch(r'([0-9a-f]{2})/\1[0-9a-f]{30}\.(png|webp)', r): sys.exit('unexpected file: ' + r)
            i = zipfile.ZipInfo(r, (2026, 1, 1, 0, 0, 0)); i.external_attr = 0o644 << 16; z.writestr(i, open(os.path.join(d, f), 'rb').read()); n += 1
print(n, 'pictures')
P
S="$(shasum -a 256 "$O/p.zip" | cut -c1-64)"; N="GodsWar-HiTex-${S:0:12}.zip"; mv "$O/p.zip" "$O/$N"; echo "$S $(stat -f %z "$O/$N") $N" | tee -a "$O/hitex.txt"
done
