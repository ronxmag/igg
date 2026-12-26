#!/usr/bin/env bash
# Build the GodsWar launcher for YOUR server: the small program your players download. It fetches the game from
# your website, keeps it up to date, shows your news and starts the game.
#
#   tools/make-launcher.sh                      reads your setup.sh answers (run it on the server, or copy them)
#   tools/make-launcher.sh --site play.example.com --key KEYFILE
#
#   --site NAME   your website's name (the one setup.sh printed as "Sign-up website", without https://)
#   --key FILE    the launcher update key's public half (setup.sh wrote it to /etc/godswar/update-public.b64,
#                 or local/secrets/update-public.b64 on a Mac); the key's private half stays on your server
#   --login IP    your login server's IP address: lets the launcher keep players' skill bars and settings on your
#                 website between computers (default from setup.sh's answers; without it that part stays off)
#   --out DIR     where the launchers go (default dist/launcher)
#
# On a Mac this builds both launchers (Mac app + Windows exe; needs Go and the Xcode command line tools).
# On Linux it builds the Windows exe only (the Mac app has to be built on a Mac); it needs Go 1.22+.
# Put the results on your website with launcher/publish_downloads.sh (see START-HERE.md, step 5).
set -euo pipefail
REPO=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
SITE=""; KEY=""; LOGIN=""; OUT="$REPO/dist/launcher"
while [ $# -gt 0 ]; do
  case "$1" in
    --site) SITE=${2:?}; shift ;; --key) KEY=${2:?}; shift ;; --out) OUT=${2:?}; shift ;; --login) LOGIN=${2:?}; shift ;;
    -h|--help) sed -n '2,/^set -euo/p' "$0" | sed -e '$d' -e 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown option $1 (see --help)" >&2; exit 2 ;;
  esac; shift
done
# Defaults from the last setup.sh run.
for st in /etc/godswar/setup.env "$REPO/local/setup-state.env"; do
  [ -r "$st" ] || continue
  if [ -z "$SITE" ]; then
    d=$(sed -n 's/^GODSWAR_DOMAIN="\{0,1\}\([^"]*\)"\{0,1\}$/\1/p' "$st" | tail -1)
    h=$(sed -n 's/^GODSWAR_HOST="\{0,1\}\([^"]*\)"\{0,1\}$/\1/p' "$st" | tail -1)
    if [ -n "$d" ] && [ "$d" != none ]; then SITE=$d; elif [ -n "$h" ]; then SITE="${h//./-}.sslip.io"; fi
  fi
  [ -n "$LOGIN" ] || LOGIN=$(sed -n 's/^GODSWAR_HOST="\{0,1\}\([0-9.]*\)"\{0,1\}$/\1/p' "$st" | tail -1)
  [ -n "$KEY" ] || for k in /etc/godswar/update-public.b64 "$REPO/local/secrets/update-public.b64"; do [ -r "$k" ] && { KEY=$k; break; }; done
done
[ -n "$SITE" ] || { echo "Which website? Use --site your.domain (setup.sh printed it as 'Sign-up website')." >&2; exit 1; }
[ -n "$KEY" ] && [ -r "$KEY" ] || { echo "Need the update key's public half: --key FILE (setup.sh made /etc/godswar/update-public.b64; tools/make-update-key.sh makes one)." >&2; exit 1; }
command -v go >/dev/null || { echo "Go is not installed: https://go.dev/dl/ (or 'sudo apt install golang-go' on Ubuntu 24.04+)." >&2; exit 1; }
SITE=${SITE#https://}; SITE=${SITE%%/*}
export GW_MANIFEST_URL="https://$SITE/downloads/manifest.json"
export GW_UPDATE_PUBKEY="$(tr -d ' \r\n' < "$KEY")"
export GW_NEWS_HOST="$SITE"
grep -q api/settings/v2 "$REPO/signup/app/gwsignup.py" || LOGIN=""   # settings sync needs a website that has it
export GW_LOGIN_ADDR="${LOGIN:+$LOGIN:6999}"
mkdir -p "$OUT"
echo "Building the launcher for https://$SITE"
cd "$REPO/launcher"
if [ "$(uname -s)" = Darwin ]; then
  ./build.sh "$OUT"
else
  VER="$(sed -n 's/^const Version = "\(.*\)"/\1/p' launcher.go)"
  VCR=vcredist/vcredist_x86.exe; VCSUM="$(sed -n 's/^const VCRedistSHA256 = "\(.*\)"/\1/p' runtime_windows.go)"
  [ -f "$VCR" ] || { mkdir -p vcredist; curl -fsSL --proto =https -o "$VCR" "https://download.microsoft.com/download/8/b/4/8b42259f-5d70-43f4-ac2e-4b208fd8d66a/vcredist_x86.EXE"; }
  [ "$(sha256sum "$VCR" | cut -d' ' -f1)" = "$VCSUM" ] || { echo "$VCR does not match its pinned checksum" >&2; exit 1; }
  GOOS=windows GOARCH=386 CGO_ENABLED=0 go build -trimpath \
    -ldflags "-s -w -X main.PublicKey=$GW_UPDATE_PUBKEY -X main.DefaultManifestURL=$GW_MANIFEST_URL -X main.NewsHost=$GW_NEWS_HOST${GW_LOGIN_ADDR:+ -X main.syncLiveLogin=$GW_LOGIN_ADDR} -H windowsgui" \
    -o "$OUT/gwlauncher-windows-$VER.exe" .
  echo "Built $OUT/gwlauncher-windows-$VER.exe (the Mac app needs a Mac: run this script there with --site and --key)."
fi
echo "Done. Launchers in $OUT. They download from $GW_MANIFEST_URL"
