#!/bin/bash
# Builds the GodsWar launcher: Mac app (universal) and Windows exe (32-bit).
# Usage: build.sh OUTDIR     -> OUTDIR/GodsWar Launcher.app, gwlauncher-mac-VER, gwlauncher-windows-VER.exe
set -euo pipefail
cd "$(dirname "$0")"
OUT="$(cd "${1:?usage: build.sh OUTDIR}" 2>/dev/null && pwd || (mkdir -p "$1" && cd "$1" && pwd))"
VER="$(sed -n 's/^const Version = "\(.*\)"/\1/p' launcher.go)"
: "${GW_MANIFEST_URL:?set GW_MANIFEST_URL, e.g. https://your.host/downloads/manifest.json}"
: "${GW_UPDATE_PUBKEY:?set GW_UPDATE_PUBKEY, the base64 public key printed by tools/make-update-key.sh}"
LDF="-s -w -X main.PublicKey=$GW_UPDATE_PUBKEY -X main.DefaultManifestURL=$GW_MANIFEST_URL${GW_NEWS_HOST:+ -X main.NewsHost=$GW_NEWS_HOST}${GW_LOGIN_ADDR:+ -X main.syncLiveLogin=$GW_LOGIN_ADDR}"
go test ./... >/dev/null
# The Mac build uses cgo for the launcher window (AppKit, gui_window_darwin.m); one build per architecture, then lipo.
export MACOSX_DEPLOYMENT_TARGET=11.0
GOOS=darwin GOARCH=arm64 CGO_ENABLED=1 CC="clang -arch arm64" go build -trimpath -ldflags "$LDF" -o "$OUT/.arm64" .
GOOS=darwin GOARCH=amd64 CGO_ENABLED=1 CC="clang -arch x86_64" go build -trimpath -ldflags "$LDF" -o "$OUT/.amd64" .
lipo -create "$OUT/.arm64" "$OUT/.amd64" -output "$OUT/gwlauncher-mac-$VER"
rm "$OUT/.arm64" "$OUT/.amd64"; chmod 755 "$OUT/gwlauncher-mac-$VER"
# Developer ID signing (tools/notarise/README.md): only when a "Developer ID Application" identity and the gwnotary
# notarytool profile both exist; otherwise "skipped" and nothing changes. Runs here, before the binary is copied into the
# app and before publish_downloads.sh hashes it for the manifest (launchers self-update to this bare file).
NOTARISE="$(cd ../../.. && pwd)/tools/notarise/notarise.sh"
export GW_NOTARISE="${GW_NOTARISE:-0}"   # off unless GW_NOTARISE=1: a signed app shows the name on the certificate to players
[ ! -f "$NOTARISE" ] || bash "$NOTARISE" --binary "$OUT/gwlauncher-mac-$VER"
# Microsoft's VC++ 2005 SP1 (MFC security update) x86 redistributable, embedded in the Windows exe (runtime_windows.go).
# Not in git: fetched from microsoft.com when missing and always checked against the pinned sha256.
VCR=vcredist/vcredist_x86.exe; VCSUM="$(sed -n 's/^const VCRedistSHA256 = "\(.*\)"/\1/p' runtime_windows.go)"
[ -f "$VCR" ] || { mkdir -p vcredist; curl -fsSL --proto =https -o "$VCR" "https://download.microsoft.com/download/8/b/4/8b42259f-5d70-43f4-ac2e-4b208fd8d66a/vcredist_x86.EXE"; }
[ "$(shasum -a 256 "$VCR" | cut -d' ' -f1)" = "$VCSUM" ] || { echo "$VCR does not match $VCSUM" >&2; exit 1; }
# -H windowsgui: no console window behind the launcher window (logs go to %LOCALAPPDATA%\GodsWar\launcher.log).
# ICON (the admin 25 Nov, launcher 1.0.6): the GodsWar "G" as the exe's icon 1 (Explorer, taskbar, shortcuts; the window class
# loads icon 1 too) plus version info, through a resource object Go links in for windows/386 only. Needs
# i686-w64-mingw32-windres and icons-igg/GodsWar.ico (not in the public copy, which then builds without an icon).
SYSO=rsrc_windows_386.syso; rm -f "$SYSO"
if [ -f icons-igg/GodsWar.ico ] && command -v i686-w64-mingw32-windres >/dev/null; then
  N="$(echo "$VER.0.0.0" | cut -d. -f1-4 | tr . ,)"   # always four numbers (1.0.7 -> 1,0,7,0)
  cat > "$OUT/gwlauncher.rc" <<RC
1 ICON "$(pwd)/icons-igg/GodsWar.ico"
1 VERSIONINFO FILEVERSION $N PRODUCTVERSION $N
BEGIN
  BLOCK "StringFileInfo" BEGIN BLOCK "040904b0" BEGIN
    VALUE "FileDescription", "GodsWar Launcher"
    VALUE "ProductName", "GodsWar"
    VALUE "FileVersion", "$VER"
    VALUE "ProductVersion", "$VER"
    VALUE "OriginalFilename", "GodsWar-Launcher.exe"
  END END
  BLOCK "VarFileInfo" BEGIN VALUE "Translation", 0x409, 1200 END
END
RC
  i686-w64-mingw32-windres -O coff -F pe-i386 -i "$OUT/gwlauncher.rc" -o "$SYSO"
else
  echo "warning: no Windows icon (icons-igg/GodsWar.ico or i686-w64-mingw32-windres missing)" >&2
fi
GOOS=windows GOARCH=386 CGO_ENABLED=0 go build -trimpath -ldflags "$LDF -H windowsgui" -o "$OUT/gwlauncher-windows-$VER.exe" .
rm -f "$SYSO" "$OUT/gwlauncher.rc"
APP="$OUT/GodsWar Launcher.app"
rm -rf "$APP"; mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$OUT/gwlauncher-mac-$VER" "$APP/Contents/MacOS/GodsWarLauncher"
# ICON: the "G" from icons-igg/ (the old ../../GodsWar-App-Build path only exists in the private tree, so builds from
# godswar-dev shipped without an icon up to 1.0.5).
ICON=icons-igg/GodsWar.icns; [ -f "$ICON" ] || ICON="$(cd ../.. && pwd)/GodsWar-App-Build/GodsWar.icns"
if [ -f "$ICON" ]; then cp "$ICON" "$APP/Contents/Resources/GodsWar.icns"; else echo "warning: no Mac app icon" >&2; fi
cat > "$APP/Contents/Info.plist" <<PL
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleName</key><string>GodsWar</string>
<key>CFBundleDisplayName</key><string>GodsWar</string>
<key>CFBundleExecutable</key><string>GodsWarLauncher</string>
<key>CFBundleIdentifier</key><string>org.preservation.godswar.launcher</string>
<key>CFBundleIconFile</key><string>GodsWar</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>$VER</string>
<key>CFBundleVersion</key><string>$VER</string>
<key>NSHighResolutionCapable</key><true/>
<key>LSMinimumSystemVersion</key><string>11.0</string>
<key>LSUIElement</key><true/>
</dict></plist>
PL
codesign --force --sign - "$APP"; codesign --verify --strict "$APP"
# Same condition: hardened runtime, notarised and stapled before publish_downloads.sh zips it (GodsWar-Launcher-mac.zip).
[ ! -f "$NOTARISE" ] || bash "$NOTARISE" "$APP"
echo "built $VER in $OUT"
