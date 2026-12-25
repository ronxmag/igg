# GodsWar Native (macOS, Apple Silicon)

Runs the Windows game client (`GodsWar.exe`, 32-bit x86) on a Mac without Wine. The x86 code runs in a patched
[unicorn](https://www.unicorn-engine.org/) 2.1.4 CPU emulator; the Windows parts the client calls (kernel32, user32,
gdi32, Direct3D 9, DirectSound, Winsock and others) are written again in `host/`. Direct3D 9 is drawn with Metal
(`host/mtl.m`) or, with `renderer=cpu`, by a software rasteriser. The window is a Cocoa view.

This folder is the source of the published "GodsWar Native" Mac app; [VERSIONS.md](../VERSIONS.md) says which version.
The game client and its pictures are not included: the app packs your own client.

## Build

Needs the Xcode command line tools, cmake and ninja. `build-app.sh` and `build-dist.sh` need an Apple Silicon Mac.

1. Download `unicorn-2.1.4.tar.gz` from the unicorn releases page and unpack it as `third_party/unicorn-2.1.4`. Then:

   ```bash
   cd third_party && patch -p0 < unicorn-2.1.4-gwhost.patch && ./build-unicorn.sh
   ```

   It writes `third_party/lib/libunicorn-gw.a`.
2. `./build.sh` builds `build/gwhost` (no window, for tests). `./build-app.sh` builds `build/gwplay` (the windowed program).
3. `./build-dist.sh` makes the finished app and zip in `dist/`. Tell it about your own server first:

   | Setting | What |
   |---|---|
   | `GW_SRCAPP` | the `Contents` folder of a Mac `GodsWar.app` that holds your client in `Resources/Client` |
   | `GW_SERVER_IP` | your login server's IP address |
   | `GW_SITE` | your website, for example `play.example.com` |
   | `GW_UPDATE_PUBKEY` | the public half of your update key (`tools/make-update-key.sh`) |
   | `GW_NOHITEX=1` | leave the sharp interface pictures out (you need your own set for them, see `build-hitex.sh`) |

   Export them, so that `build-app.sh`, which it runs, sees them too.

`gwupdate/` is the updater inside the app (Swift). `licences/` is what the app shows under "Licence and Source Code": put your own
address in its `README.txt` before you give your build to anyone. `tools/check_ini_values.py` checks the client's settings files while
packing. `tools/skill_ids.py` lists the skills a client knows; `launcher/publish_downloads.sh` checks it before a release.

`host/fastx_ok.h` lists the models that the program reads itself, which is much faster. Every other model is loaded by the game's own
`d3dx9_31.dll`: right, only slower. `build-dist.sh` runs `tools/fastx_check.sh`; if your client has new models it says FASTX-NEW, and
`tools/fastx_rebuild.sh` makes the lists again. `GW_FASTX=0` switches the fast reading off.

`host/pad_mac.m` reads a controller through Apple's GameController framework and puts its state where our client from 1.5.39 on looks
for it. With another client it does nothing.

Settings: `~/Library/Application Support/GodsWar Native/settings.ini`; `play-settings.example.ini` shows the keys.
With `GW_SERVER_IP` and `GW_SITE` set, skill bars and settings follow the account through your website, if the `signup/` here has
`/api/settings/v2` (`build-app.sh` checks; a player can switch it off with `GW_SYNC=0`).

## Changes to the client in memory

`tools/uiscale_skip_patch.py` (skips a whole-interface rescale while loading) and `tools/cull_sse_patch.py` (faster
visibility test) show what the host changes while the game loads. `tools/rank_display_patch.py` is applied to the client
program itself: it lets the server's `/rank` command lower the glow a player shows.

## Licence

GNU General Public License version 2, because the program links unicorn (GPL-2): see `COPYING`. Our changes to unicorn
are in `third_party/unicorn-2.1.4-gwhost.patch`.
