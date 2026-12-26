#!/bin/bash
# Builds the launcher, signs the manifest and publishes launcher + client downloads to the VPS.
# Usage: publish_downloads.sh <client version> <mac client zip> <windows client zip>
#   (pass "-" for a client zip to keep what is already published for that platform: not supported yet; pass both)
# Native engine (launcher 1.0.2+): NATIVE_ZIP=path NATIVE_VER=0.5 publishes a new GodsWar Native app zip; without them the
# native entry of the live manifest is carried over (signature checked), so a client release never drops it.
# CLIENT_REL=N (the clients' Client/.client-release, e.g. 16 for 1.5.6) goes into the manifest so launcher 1.0.3+ can patch
# Windows in place through the update channel; without it Windows players get the full zip (a warning is printed).
# WIN_LAUNCHER_EXE=path: publish that tested Windows exe instead of the fresh build.
# MAC_LAUNCHER_BIN=path + MAC_LAUNCHER_ZIP=path: the same for the Mac launcher (the served gwlauncher-mac-VER and
# GodsWar-Launcher-mac.zip), for a client-only publish while launcher/ on main holds unreleased changes.
# News (launcher 1.0.4+ "What's new" box): the 3 newest posts of the player site, read from COMMITTED godswar-dev
# origin/main signup/templates/_news.html (GODSWAR_DEV=path overrides the repo, NEWS_SRC=file a template file, NEWS=0 = none).
# News reaches launchers only when the manifest is re-signed, i.e. by this script.
# Launcher version comes from `const Version` in launcher.go: bump it before publishing a new launcher.
# Retention (17 Dec 2026): after the new manifest is live, tools/prune_downloads.py runs on the VPS and removes old files
# from files/: per channel (Mac/Windows client zip, Native zip, Mac/Windows launcher) it keeps the live version, anything
# newer and the previous one, and never a file the live manifest, the player site or the update channel names.
# PRUNE=dry only lists what it would remove; PRUNE=0 skips it. By hand: ssh "$GW_PUBLISH_HOST" 'sudo -n python3 -I - [--apply]' < tools/prune_downloads.py
# The signing key: GW_PATCH_KEY, default local/update-private.pem (tools/make-update-key.sh). Never commit it.
set -euo pipefail
cd "$(dirname "$0")"
HERE="$(pwd)"
CV="${1:?client version}" MAC="${2:?mac client zip}" WIN="${3:?windows client zip}"
KEY="${GW_PATCH_KEY:-../local/update-private.pem}"   # made by tools/make-update-key.sh
: "${GW_PUBLISH_HOST:?set GW_PUBLISH_HOST to the ssh host that serves /var/www/gwdownloads}"
# SKILL-BAR GUARD gate (23 Dec 2026): the site, launcher and Native empty skill-bar slots whose id is not in their copy of
# the client's Magic.ini (native/exe-port/tools/skill_ids.py). A client with new skills must update those lists first,
# or players' valid new skills would be wiped. Checked on every client and Native zip published here.
SKCHECK="$HERE/../native/tools/skill_ids.py"
for z in "$MAC" "$WIN" ${NATIVE_ZIP:+"$NATIVE_ZIP"}; do
  mi="$(zipinfo -1 "$z" | grep -E '(^|/)Localization/en_us/Settings/Sys/Magic\.ini$' | head -1)"
  [ -n "$mi" ] || { echo "no en_us Magic.ini in $z" >&2; exit 1; }
  t="$(mktemp)"; unzip -p "$z" "$mi" > "$t"
  python3 -I "$SKCHECK" "$t" --check >/dev/null || { rm -f "$t"; echo "skill ids in $z differ from the guard lists: run python3 $SKCHECK <Magic.ini> --check, update gwsignup.py / setsync_skill.go / setsync.c, deploy the site first" >&2; exit 1; }
  rm -f "$t"
done
echo "skill-bar guard lists match Magic.ini of every zip"
# SOUND-ON GATE (23 Dec 2026, after Native 0.8.4 crashed at the login screen with sound on: every test had run under
# GW_APP_TEST, which turns audio off). A Native zip is published only with NATIVE_SOUNDCHECK=file, the output of
# native/exe-port/tools/soundcheck.sh run on THIS zip unpacked (no GW_APP_TEST, sound on): at least 3 PASS lines for the
# zip's own app-version, one of them in the world, and no FAIL line for it.
if [ -n "${NATIVE_ZIP:-}" ]; then
  SC="${NATIVE_SOUNDCHECK:?NATIVE_SOUNDCHECK = soundcheck.sh output for this Native zip (sound-on starts without GW_APP_TEST)}"
  NAV="$(unzip -p "$NATIVE_ZIP" 'GodsWar Native.app/Contents/Resources/app-version' | tr -d '[:space:]')"
  [ -n "$NAV" ] || { echo "no app-version in $NATIVE_ZIP" >&2; exit 1; }
  np="$(grep -cF "($NAV): PASS" "$SC" || true)"; nf="$(grep -cF "($NAV): FAIL" "$SC" || true)"; nw="$(grep -F "($NAV): PASS" "$SC" | grep -c 'shot .*\.png' || true)"
  [ "$np" -ge 3 ] && [ "$nf" = 0 ] && [ "$nw" -ge 1 ] || { echo "sound-on check for $NAV: $np pass, $nf fail, $nw in the world (need >= 3, 0, >= 1) in $SC" >&2; exit 1; }
  echo "sound-on check: $np clean starts of $NAV ($nw in the world)"
fi
STAGE="$(mktemp -d)"
./build.sh "$STAGE" >/dev/null
LV="$(sed -n 's/^const Version = "\(.*\)"/\1/p' launcher.go)"
# WIN_LAUNCHER_EXE=path publishes that exact Windows exe (the one tested in the VM) instead of this fresh build;
# it must be the same version (a rebuild differs only in the embedded git stamp).
if [ -n "${WIN_LAUNCHER_EXE:-}" ]; then
  go version -m "$WIN_LAUNCHER_EXE" | grep -q 'path[[:space:]]*gwlauncher' || { echo "$WIN_LAUNCHER_EXE is not a gwlauncher build" >&2; exit 1; }
  cp "$WIN_LAUNCHER_EXE" "$STAGE/gwlauncher-windows-$LV.exe"
fi
cp -c "$MAC" "$STAGE/GodsWar-mac-$CV.zip"; cp -c "$WIN" "$STAGE/GodsWar-windows-$CV.zip"
if [ -n "${MAC_LAUNCHER_BIN:-}" ]; then
  [ "$(unzip -p "${MAC_LAUNCHER_ZIP:?MAC_LAUNCHER_ZIP with MAC_LAUNCHER_BIN}" 'GodsWar Launcher.app/Contents/MacOS/GodsWarLauncher' | shasum -a 256 | cut -d' ' -f1)" = "${MAC_APP_SHA:?MAC_APP_SHA = the sha256 of the program inside that zip}" ] || { echo "$MAC_LAUNCHER_ZIP does not hold the expected launcher" >&2; exit 1; }
  cp "$MAC_LAUNCHER_BIN" "$STAGE/gwlauncher-mac-$LV"; cp "$MAC_LAUNCHER_ZIP" "$STAGE/GodsWar-Launcher-mac.zip"
else
  ditto -c -k --sequesterRsrc --keepParent "$STAGE/GodsWar Launcher.app" "$STAGE/GodsWar-Launcher-mac.zip"
fi
cp "$STAGE/gwlauncher-windows-$LV.exe" "$STAGE/GodsWar-Launcher-windows.exe"
NATIVE_ARGS=(); NATIVE_FILE=()
if [ -n "${NATIVE_ZIP:-}" ]; then
  NZ="GodsWar-Native-mac-${NATIVE_VER:?NATIVE_VER with NATIVE_ZIP}.zip"; cp -c "$NATIVE_ZIP" "$STAGE/$NZ"
  NATIVE_ARGS=(-mac-native "$NZ" -native-version "$NATIVE_VER"); NATIVE_FILE=("$NZ")
fi
[ -n "${CLIENT_REL:-}" ] || echo "warning: CLIENT_REL not set; Windows players will download the full client zip" >&2
NEWS_ARGS=()
if [ "${NEWS:-1}" != 0 ]; then
  SRC="$STAGE/_news.html"
  if [ -n "${NEWS_SRC:-}" ]; then cp "$NEWS_SRC" "$SRC"
  else cat "$HERE/../signup/templates/_news.html" > "$SRC" || : > "$SRC"; fi
  python3 -I tools/news_from_site.py "$SRC" > "$STAGE/news.json" && NEWS_ARGS=(-news "$STAGE/news.json")
fi
go run ./tools/gwpublish -key "$KEY" -dir "$STAGE" -client-version "$CV" -client-release "${CLIENT_REL:-0}" ${NEWS_ARGS[@]+"${NEWS_ARGS[@]}"} ${NATIVE_ARGS[@]+"${NATIVE_ARGS[@]}"} \
  -mac-client "GodsWar-mac-$CV.zip" -windows-client "GodsWar-windows-$CV.zip" \
  -launcher-version "$LV" -mac-launcher "gwlauncher-mac-$LV" -windows-launcher "gwlauncher-windows-$LV.exe"
cd "$STAGE"
rsync --partial --inplace --timeout=60 -e ssh GodsWar-mac-$CV.zip GodsWar-windows-$CV.zip gwlauncher-mac-$LV gwlauncher-windows-$LV.exe \
  GodsWar-Launcher-mac.zip GodsWar-Launcher-windows.exe ${NATIVE_FILE[@]+"${NATIVE_FILE[@]}"} "$GW_PUBLISH_HOST:/var/www/gwdownloads/files/"
scp -q manifest.json manifest.json.sig "$GW_PUBLISH_HOST:"
ssh "$GW_PUBLISH_HOST" 'sudo -n chmod 644 /var/www/gwdownloads/files/* && sudo -n install -m644 ~/manifest.json ~/manifest.json.sig /var/www/gwdownloads/ && rm ~/manifest.json ~/manifest.json.sig'   # manifest last
case "${PRUNE:-1}" in
  0) echo "download retention skipped (PRUNE=0)" ;;
  dry) ssh "$GW_PUBLISH_HOST" 'sudo -n python3 -I -' < "$HERE/tools/prune_downloads.py" || echo "warning: download retention dry run failed" >&2 ;;
  *) ssh "$GW_PUBLISH_HOST" 'sudo -n python3 -I - --apply' < "$HERE/tools/prune_downloads.py" || echo "warning: download retention failed; files/ was not pruned" >&2 ;;
esac
echo "published client $CV, launcher $LV"
