#!/bin/bash
# build-dist.sh : player package of the native client (NOT published by this script).
#   dist/<ver>/GodsWar Native.app   Contents/MacOS/{GodsWar Native (launcher), gwplay, gwupdate}, Resources/Client (the published
#                             client of the Wine app's newest release: client-1.5.2 build), Resources/app-version
#   dist/<ver>/GodsWar-Native-mac-<ver>.zip (+ SHA256SUMS.txt)
# Launcher: first run (or new app version) clones Resources/Client to ~/Library/Application Support/GodsWar Native/Client,
# writes settings.ini there (LIVE server default), runs gwupdate on that copy (same signed channel as the Wine app,
# GW_AUTO_UPDATE=0 skips it), then execs gwplay. Ad-hoc signed, or Developer ID + notarised (hardened runtime with
# allow-jit on gwplay) when tools/notarise finds the admin's identity and profile.
set -euo pipefail
cd "$(dirname "$0")"
VER="${GW_VER:-0.8.20}"; STAMP=$(date +%Y%m%d%H%M)
SRCAPP="${GW_SRCAPP:?GW_SRCAPP = the Contents folder of a GodsWar.app that holds your client (Resources/Client)}"
: "${GW_SERVER_IP:?GW_SERVER_IP = your login server}" "${GW_SITE:?GW_SITE = your website, e.g. play.example.com}" "${GW_UPDATE_PUBKEY:?GW_UPDATE_PUBKEY = the public key of tools/make-update-key.sh}"
./build-app.sh   # always: on 24 Dec 2026 an old build/gwplay was packed under a new version number and a fix was missing
grep -q dirty build/commit.txt && [ "${GW_DIRTY:-0}" != 1 ] && { echo "uncommitted changes: commit first (GW_DIRTY=1 for a test build)"; exit 1; }
OUT="dist/$VER"; rm -rf "$OUT"; mkdir -p "$OUT"; APP="$OUT/GodsWar Native.app"; M="$APP/Contents/MacOS"; R="$APP/Contents/Resources"
mkdir -p "$M" "$R"
cp build/gwplay "$M/gwplay"
strip -S "$M/gwplay"   # drops only the debug notes: they name the folder this was built in (/Users/...). The code stays the same
[ "$(strings - "$M/gwplay" | grep -c '/Users/' || true)" = 0 ] || { echo "the program still names a folder of this Mac: not packed"; exit 1; }
# 0.8.1 (O62): gwupdate is built here for the app's minimum macOS (12.0) instead of copying the Wine app's (built for 13.0).
MACOSX_DEPLOYMENT_TARGET="${MACOSX_DEPLOYMENT_TARGET:-12.0}" bash gwupdate/build.sh "$M/gwupdate"
cp -Rc "$SRCAPP/Resources/Client" "$R/Client"; find "$R/Client" -name .DS_Store -delete
# No INI value may overrun the game's 512-byte INI buffer (O90, the old fault at System > Quit). The long skill lists are allowed only
# when the packed gwplay itself carries the bigger buffer (inibuf_apply in host/core.c).
GUARD="${GW_INIGUARD:-tools/check_ini_values.py}"; [ -f "$GUARD" ] || { echo "no $GUARD"; exit 1; }
[ -f "$R/Client/Localization/en_us/Settings/Sys/Skill.ini" ] || { echo "no Skill.ini in the packed client"; exit 1; }
FIXED=""; ! grep -qa "inibuf: long INI values have room" "$M/gwplay" || FIXED=--fixed
python3 -I "$GUARD" "$R/Client" $FIXED || { echo "INI value too long: not packed"; exit 1; }
echo "$VER.$STAMP" > "$R/app-version"
bash tools/fastx_check.sh "$R/Client"   # FASTX-NEW: right but slow models, see tools/fastx_rebuild.sh
mkdir -p "$R/Licences"; cp licences/README.txt licences/GPL-2.0.txt "$R/Licences/" || exit 1   # GPL-2 (unicorn): the text and where the source is; the app menu opens README.txt
[ "${GW_NOHITEX:-0}" = 1 ] || cp dist/hitex/hitex.txt "$R/hitex.txt"   # build-hitex.sh; GW_NOHITEX=1: an app without the sharp interface pictures
cat > "$M/GodsWar Native" <<'SH'
#!/bin/bash
# GodsWar Native launcher (exe-port). Data: ~/Library/Application Support/GodsWar Native (Client copy, settings.ini, run/, updates/).
MACOS="$(cd "$(dirname "$0")" && pwd)"; RES="$MACOS/../Resources"; SUP="${GW_NATIVE_SUPPORT:-$HOME/Library/Application Support/GodsWar Native}"
# GW_NATIVE_SUPPORT=folder: tests only, so they never touch the player's data folder (gwplay reads the same variable).
export GW_NATIVE_SUPPORT="$SUP"
GAME="$SUP/Client"; SET="$SUP/settings.ini"; LOG="$SUP/launcher.log"; mkdir -p "$SUP"
unset GW_NOTICE; exec >>"$LOG" 2>&1; echo "== $(date '+%F %T') launch $(cat "$RES/app-version")"
VER="$(cat "$RES/app-version")"
# Native 0.7.2: another game window may be running on the same Client folder (New Window / open -n, W46 multi-login): then
# leave the folder alone (no client reinstall, no gwupdate under a running game) and just start this window.
RUNNING=0; pgrep -f -- "/gwplay --settings $SET" >/dev/null 2>&1 && RUNNING=1 && echo "another window is running: no update this time"
if [ "$RUNNING" = 0 ] && { [ ! -f "$GAME/GodsWar.exe" ] || [ "$(cat "$GAME/.app-version" 2>/dev/null)" != "$VER" ]; }; then
  echo "installing client copy"; rm -rf "$GAME.new"
  /bin/cp -Rc "$RES/Client" "$GAME.new" 2>/dev/null || /bin/cp -R "$RES/Client" "$GAME.new" || { echo "client copy failed"; exit 1; }
  echo "$VER" > "$GAME.new/.app-version"; rm -rf "$GAME"; mv "$GAME.new" "$GAME"
fi
if [ ! -f "$SET" ]; then
  printf '# GodsWar Native settings (edit with the game closed)\nclient=%s\nserver=YOUR_SERVER_IP\nport=6999\nsound=1\navatar=2\nwidth=1024\nheight=768\n' "$GAME" > "$SET"; chmod 600 "$SET"
fi
if [ "${GW_AUTO_UPDATE:-1}" = 1 ] && [ "$RUNNING" = 0 ]; then
  "$MACOS/gwupdate" --client "$GAME" --work "$SUP/updates" --channel-url "https://YOUR-DOMAIN.example/updates/stable/" \
    --public-key "YOUR_UPDATE_PUBKEY" & U=$!
  for i in $(seq 1 120); do kill -0 $U 2>/dev/null || break; sleep 0.5; done
  # Native 0.8.12: a failed or unfinished update is no longer silent: gwplay shows GW_NOTICE over the window for a while
  # (same words as the Wine app). No internet is exit 0 and shows nothing.
  if kill $U 2>/dev/null; then wait $U 2>/dev/null; r=timeout; echo "gwupdate timed out; starting with the files we have"
  else wait $U; r=$?; echo "gwupdate exit $r"; fi
  [ "$r" = 0 ] || export GW_NOTICE="The game could not update, so you are playing the older version. It tries again next start."
fi
# Sharp interface pictures (0.8.8): one separate download beside the Client folder, so app updates keep it. Resources/hitex.txt =
# "sha256 bytes name". It is fetched in the background while the game runs and used from the next start; until then, and
# whenever anything is wrong with it, the game shows its original pictures. One try per start, low priority, at most 3 MB/s; unpacked only when
# size and SHA-256 match (hitex.txt is inside the signed app). hitex=0 in settings.ini switches it off.
# 0.8.10: a second line names a small add-on pack; its pictures win over the first pack's (GW_HITEX_ADD), so new icons are a small download.
HX="$SUP/HiTex"; HSHA=""; HNAME=""; ASHA=""; ALEN=""; ANAME=""
[ ! -f "$RES/hitex.txt" ] || { read -r HSHA HLEN HNAME; read -r ASHA ALEN ANAME; } < "$RES/hitex.txt"; HD="$HX/${HSHA:0:12}"; AD="$HX/${ASHA:0:12}"
fetch_pack() { # sha bytes name folder ; runs in $HX
  local F="$3.part" free PR='=https' r; [ ! -f "$4/.complete" ] || return 0
  free=$(df -k . | awk 'NR==2{print $4}'); [ "${free:-0}" -gt $(($2 / 1024 * 3)) ] || { echo "sharp pictures: not enough free disk"; return 1; }
  [ -z "${GW_HITEX_URL:-}" ] || PR='=https,file'   # tests may use a local folder
  nice -n 19 curl -fsSL --proto "$PR" --proto-redir '=https' --max-redirs 2 --limit-rate 3M --max-filesize "$2" --connect-timeout 20 --speed-limit 2000 --speed-time 60 -C - -o "$F" "${GW_HITEX_URL:-https://YOUR-DOMAIN.example/downloads/files}/$3"; r=$?
  [ "$(stat -f %z "$F" 2>/dev/null)" = "$2" ] || { echo "sharp pictures: download not finished (curl $r), continues at the next start"; [ "$(stat -f %z "$F" 2>/dev/null || echo 0)" -lt "$2" ] || rm -f "$F"; return 1; }
  [ "$(shasum -a 256 "$F" | cut -c1-64)" = "$1" ] || { echo "sharp pictures: wrong checksum, thrown away"; rm -f "$F"; return 1; }
  rm -rf new; nice -n 19 ditto -x -k "$F" new && [ -z "$(find new \( -type l -o -name "* *" \) -print -quit)" ] && touch new/.complete && rm -rf "$4" && mv new "$4" && rm -f "$F" && echo "sharp pictures: ready for the next start ($3)"
}
if [ -n "$HNAME" ] && [ -z "${GW_HITEX:-}" ] && ! grep -q '^hitex=0' "$SET"; then
  if [ -f "$HD/.complete" ]; then
    export GW_HITEX="$HD"; [ -z "$ANAME" ] || [ ! -f "$AD/.complete" ] || export GW_HITEX_ADD="$AD"
    # tidy up, but never while another window plays or a download still runs
    [ "$RUNNING" = 1 ] || { read -r P < "$HX/fetch.pid" && ps -o command= -p "$P" | grep -q 'GodsWar Native'; } 2>/dev/null ||
      for d in "$HX"/*; do [ "$d" = "$HD" ] || { [ -n "$ANAME" ] && { [ "$d" = "$AD" ] || [ "$d" = "$HX/$ANAME.part" ]; }; } || rm -rf "$d"; done
  fi
  if { [ ! -f "$HD/.complete" ] || { [ -n "$ANAME" ] && [ ! -f "$AD/.complete" ]; }; } && [ "$RUNNING" = 0 ] && ! { read -r P < "$HX/fetch.pid" && ps -o command= -p "$P" | grep -q 'GodsWar Native'; } 2>/dev/null; then
    ( mkdir -p "$HX" && cd "$HX" || exit; fetch_pack "$HSHA" "$HLEN" "$HNAME" "$HD" && [ -n "$ANAME" ] && fetch_pack "$ASHA" "$ALEN" "$ANAME" "$AD" ) &
    mkdir -p "$HX"; echo $! > "$HX/fetch.pid"
  fi
fi
exec "$MACOS/gwplay" --settings "$SET" "$@"
SH
sed -i '' -e "s|YOUR_SERVER_IP|$GW_SERVER_IP|g" -e "s|YOUR-DOMAIN.example|$GW_SITE|g" -e "s|YOUR_UPDATE_PUBKEY|$GW_UPDATE_PUBKEY|g" "$M/GodsWar Native"
chmod +x "$M/GodsWar Native"
# GodsWar "G" icon for Finder and the Dock (the admin 26 Nov). Private art (icons-igg is not in git or the public package):
# without it the bundle builds with the generic icon. GW_ICON=path overrides.
ICON="${GW_ICON:-/path/to/GodsWar}"
ICONKEY=""
if [ -f "$ICON" ]; then mkdir -p "$APP/Contents/Resources"; cp "$ICON" "$APP/Contents/Resources/GodsWar.icns"; ICONKEY="<key>CFBundleIconFile</key><string>GodsWar</string>"; else echo "note: no GodsWar.icns ($ICON); generic icon" >&2; fi
cat > "$APP/Contents/Info.plist" <<PL
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleName</key><string>GodsWar Native</string>
<key>CFBundleDisplayName</key><string>GodsWar Native</string>
<key>CFBundleIdentifier</key><string>local.godswar.native</string>
<key>CFBundleExecutable</key><string>GodsWar Native</string>
<key>CFBundlePackageType</key><string>APPL</string>
$ICONKEY
<key>CFBundleShortVersionString</key><string>$VER</string>
<key>CFBundleVersion</key><string>$VER.$STAMP</string>
<key>LSMinimumSystemVersion</key><string>${MACOSX_DEPLOYMENT_TARGET:-12.0}</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
PL
codesign --force --deep -s - "$APP" >/dev/null 2>&1; codesign --verify --deep --strict "$APP" && echo "signature ok"
# Developer ID + notarisation (tools/notarise/README.md): only when a "Developer ID Application" identity and the
# gwnotary notarytool profile both exist; then gwplay gets the hardened runtime + allow-jit and the app is stapled before
# it is zipped below. Otherwise it prints "skipped" and changes nothing (the ad-hoc build above, byte-identical).
NOTARISE=../../tools/notarise/notarise.sh; [ ! -f "$NOTARISE" ] || GW_NOTARISE="${GW_NOTARISE:-0}" bash "$NOTARISE" "$APP" || exit 1   # off unless GW_NOTARISE=1: a signed app shows the name on the certificate to players
(cd "$OUT" && ditto -c -k --sequesterRsrc --keepParent "GodsWar Native.app" "GodsWar-Native-mac-$VER.zip" && shasum -a 256 GodsWar-Native-mac-$VER.zip > SHA256SUMS.txt && cat SHA256SUMS.txt)
du -sh "$APP" "$OUT"/*.zip
