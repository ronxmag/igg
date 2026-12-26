#!/bin/bash
# soundcheck.sh APP NAME RUNS [world] : fresh starts of a Native app bundle with SOUND ON and without GW_APP_TEST (audio is
# off in test mode). Each run gets its own new support folder (GW_NATIVE_SUPPORT) under $SC_DIR, lasts $SC_SECS (default 130)
# and passes only if gwplay is still running then and gwhost.log has no "emulation ended". "world": the run logs in on the
# private rig (rsz, 127.0.0.1:12771, rig account files) with autologin, enters the world and walks (GW_CTL, input inside
# the process only). Refuses to run against the player's own folder. Game sound plays on the Mac's output.
set -uo pipefail
APP="${1:?app}"; NAME="${2:?name}"; RUNS="${3:-3}"; MODE="${4:-}"; SECS="${SC_SECS:-130}"
SC_DIR="${SC_DIR:?SC_DIR = scratch folder for the test support folders}"
case "$SC_DIR" in "$HOME/Library/Application Support"*|"") echo "refusing: SC_DIR is in the player's Application Support" >&2; exit 2;; esac
[ -x "$APP/Contents/MacOS/GodsWar Native" ] || { echo "no app at $APP" >&2; exit 2; }
ACC="${SC_ACC:-/path/to/a/folder/with/acct.txt/and/pw.txt}"; VER="$(cat "$APP/Contents/Resources/app-version")"; pass=0
for k in $(seq 1 "$RUNS"); do
  S="$SC_DIR/$NAME-$k"; rm -rf "$S"; mkdir -p "$S"
  [ "$S" != "$HOME/Library/Application Support/GodsWar Native" ] || { echo "refusing: player folder" >&2; exit 2; }
  CTL=""; if [ "$MODE" = world ] && [ "$k" = 1 ]; then
    printf '# soundcheck\nclient=%s\nserver=127.0.0.1\nport=12771\nsound=1\navatar=2\nwidth=1024\nheight=768\nautologin=1\naccount=%s\npassword=%s\n' \
      "$S/Client" "$(head -1 $ACC/acct.txt)" "$(head -1 $ACC/pw.txt)" > "$S/settings.ini"; chmod 600 "$S/settings.ini"; CTL="$S/ctl.txt"; fi
  env GW_NATIVE_SUPPORT="$S" GW_AUTO_UPDATE=0 GW_SYNC=0 ${CTL:+GW_CTL=$CTL} "$APP/Contents/MacOS/GodsWar Native" >/dev/null 2>&1 &
  P=""; for i in $(seq 1 90); do P=$(pgrep -f "gwplay --settings $S/settings.ini" | head -1); [ -n "$P" ] && break; sleep 1; done
  t0=$(date +%s); res=""; walked=""
  while :; do sleep 2; el=$(( $(date +%s) - t0 ))
    if [ -n "$CTL" ]; then
      [ $el -ge 40 ] && [ -z "${w1:-}" ] && { w1=1; printf '0 down 512 597\n3 up 512 597\n' > "$CTL"; }        # Enter at character select
      [ $el -ge 75 ] && [ -z "${w2:-}" ] && { w2=1; printf '0 down 700 520\n3 up 700 520\n200 down 330 420\n203 up 330 420\n400 shot sc-world\n' > "$CTL"; }   # walk twice, picture
    fi
    kill -0 "$P" 2>/dev/null || { res="EXITED at ${el}s"; break; }
    [ $el -ge "$SECS" ] && { res="alive at ${el}s"; break; }
  done
  kill "$P" 2>/dev/null; sleep 2; kill -9 "$P" 2>/dev/null
  L="$S/run/gwhost.log"; crash=$(grep -a "emulation ended" "$L" 2>/dev/null | head -1)
  world=""; [ -n "$CTL" ] && world=" world: $(grep -ac 'map.*load\|EnterMap\|enter world' "$L" 2>/dev/null) map lines, shot $(ls "$S/run/shots/sc-world.png" 2>/dev/null && echo ok || echo none)"
  audio=$(grep -a "^audio: " "$L" 2>/dev/null | head -1)
  [ "${res#alive}" != "$res" ] && [ -z "$crash" ] && { ok=PASS; pass=$((pass+1)); } || ok=FAIL
  echo "$NAME run $k ($VER): $ok - $res${crash:+; $crash}; ${audio:-no audio line}$world"
  [ -f "$S/settings.ini" ] && sed -i '' '/^password=/d;/^account=/d' "$S/settings.ini"
done
echo "$NAME: $pass/$RUNS clean"
