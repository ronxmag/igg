#!/bin/bash
# Build gwhost (arm64 macOS). Default: links the patched static unicorn (third_party/build-unicorn.sh).
# GW_BREW_UNICORN=1 ./build.sh links Homebrew's stock libunicorn instead (slow store path; for A/B).
cd "$(dirname "$0")"
mkdir -p build
[ ! -f third_party/link.sh ] || third_party/link.sh || exit 1   # not in the public copy
if [ -z "$GW_BREW_UNICORN" ] && [ -f third_party/lib/libunicorn-gw.a ]; then UC="third_party/lib/libunicorn-gw.a"; DEF=-DGW_PATCHED_UC=1
else UC="-L/opt/homebrew/lib -lunicorn"; DEF=; fi
exec nice -n 15 clang -O2 -g -Wall -Wno-unused-function -Wno-unused-variable -Wno-misleading-indentation -Wno-unused-but-set-variable -Wno-deprecated-declarations \
  $DEF -I/opt/homebrew/include -Ithird_party/unicorn-2.1.4/include host/*.c host/mtl.m -fobjc-arc $UC -lpthread -liconv -lz -framework AudioToolbox -framework CoreAudio -framework Metal -framework CoreText -framework CoreGraphics -framework ImageIO -framework QuartzCore -framework Foundation -o build/gwhost "$@"
