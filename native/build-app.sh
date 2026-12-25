#!/bin/bash
# Builds the Mac app shell: build/gwplay and the bundle "build/GodsWar Native.app" (no Xcode; clang + Cocoa).
# The bundle holds only the binary; the client folder and settings stay outside (see play.command).
cd "$(dirname "$0")"
# Native 0.8.1 (O62): build for the macOS the bundle promises (LSMinimumSystemVersion below). Without this clang stamps the
# build Mac's version (minos 27.2 in 0.8.0) and older Macs refuse to load gwplay. unguarded-availability errors catch any
# API newer than the target. third_party/lib/libunicorn-gw.a must be built for the same target (build-unicorn.sh does).
export MACOSX_DEPLOYMENT_TARGET="${MACOSX_DEPLOYMENT_TARGET:-12.0}"
mkdir -p build
[ ! -f third_party/link.sh ] || third_party/link.sh || exit 1   # not in the public copy
[ -f third_party/lib/libunicorn-gw.a ] || { echo "run third_party/build-unicorn.sh first"; exit 1; }
# The commit goes into the program itself (section __gwcommit), so a package can prove which source it was built from.
git describe --always --abbrev=40 --dirty --exclude '*' > build/commit.txt
SYNC=(); if [ -n "${GW_SITE:-}" ] && grep -q api/settings/v2 ../signup/app/gwsignup.py; then SYNC=("-DGW_LIVE_IP=\"${GW_SERVER_IP:-}\"" "-DGW_SITE=\"$GW_SITE\""); fi   # settings sync: only when the website here has it
nice -n 15 clang -O2 -g -Wall -Wno-unused-function -Wno-unused-variable -Wno-misleading-indentation -Wno-unused-but-set-variable -Wno-deprecated-declarations \
  -mmacosx-version-min="$MACOSX_DEPLOYMENT_TARGET" -Werror=unguarded-availability -Werror=unguarded-availability-new \
  ${SYNC[@]+"${SYNC[@]}"} -DGW_PATCHED_UC=1 -DGW_APP=1 -I/opt/homebrew/include -Ithird_party/unicorn-2.1.4/include -fobjc-arc \
  host/*.c host/mac.m host/pad_mac.m host/mtl.m third_party/lib/libunicorn-gw.a -lpthread -liconv -lz \
  -framework Cocoa -framework QuartzCore -framework AudioToolbox -framework CoreAudio -framework Metal -framework CoreText -framework CoreGraphics -framework ImageIO -framework GameController -Wl,-sectcreate,__TEXT,__gwcommit,build/commit.txt -o build/gwplay || exit 1
APP="build/GodsWar Native.app"
mkdir -p "$APP/Contents/MacOS"
cp build/gwplay "$APP/Contents/MacOS/gwplay"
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
<key>CFBundleIdentifier</key><string>local.godswar.native</string>
<key>CFBundleExecutable</key><string>gwplay</string>
<key>CFBundlePackageType</key><string>APPL</string>
$ICONKEY
<key>CFBundleShortVersionString</key><string>0.1</string>
<key>LSMinimumSystemVersion</key><string>$MACOSX_DEPLOYMENT_TARGET</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
PL
codesign -s - --force "$APP" >/dev/null 2>&1   # ad-hoc, no hardened runtime (the emulator needs MAP_JIT)
echo "ok: build/gwplay and $APP"
