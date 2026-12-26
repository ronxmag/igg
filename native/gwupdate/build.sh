#!/bin/bash
# Builds gwupdate for Apple Silicon and Intel. Usage: build.sh <output file>
# The Command Line Tools here define module SwiftBridging twice, which stops every Swift build.
# The overlay hides the duplicate for this build only; nothing on disk changes.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
OUT="$1"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
TOOLS=/Library/Developer/CommandLineTools
# MACOSX_DEPLOYMENT_TARGET (default 12.0, was a fixed 13.0): main.swift builds clean for 12.0. SDK = the installed one
# (the pinned MacOSX26.2.sdk is gone from this Mac).
TARGET="${MACOSX_DEPLOYMENT_TARGET:-12.0}"; SDK="${GW_SDK:-$(xcrun --show-sdk-path)}"
: >"$TMP/empty.modulemap"
cat >"$TMP/overlay.yaml" <<YAML
{"version":0,"roots":[{"name":"$TOOLS/usr/include/swift","type":"directory","contents":[{"name":"module.modulemap","type":"file","external-contents":"$TMP/empty.modulemap"}]}]}
YAML
for arch in arm64 x86_64; do
    xcrun swiftc -O -vfsoverlay "$TMP/overlay.yaml" -sdk "$SDK" -target "$arch-apple-macos$TARGET" "$HERE/main.swift" -o "$TMP/gwupdate-$arch"
done
lipo -create "$TMP/gwupdate-arm64" "$TMP/gwupdate-x86_64" -output "$OUT"
