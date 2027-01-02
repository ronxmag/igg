# Changelog

## 2026-12-25 (player programs brought up to the released versions)
- `VERSIONS.md` is new: it says which released version each folder is the source of, and which commit holds earlier versions of Native.
- Launcher 1.2.4 (was 1.0.8): several game windows at once, more window sizes, skill bars and settings that follow the
  account between computers (needs a sign-up site with settings sync; `tools/make-launcher.sh --login`).
- Launcher 1.2.5: an update that cannot replace a file (the game is still open) puts every file back and asks to close the game; an update
  stopped half way is put back at the next start (`putback.go`, the same in the updater inside Native). The guard of the skill bar reads the
  skills from the installed game files (`Magic.ini`) and uses its built-in list only if that file cannot be read. The launcher knows a
  game program of ours, and not only the original one, when it sets the shape of the picture.
- GodsWar Native 0.8.28: the same guard of the skill bar (`host/setsync.c`, `tests/skill_bar_test.sh`) and the updater that puts files back.
- GodsWar Native 0.8.27: the lists of models the program may read by itself are made new for client 1.5.47 (16,380 models compared, three
  more stay with Microsoft's loader: `host/fastx_ok.h`, `tools/fastx_slow.txt`). Nothing else has changed since 0.8.26.
- GodsWar Native 0.8.26: a sound effect is heard every time it is played. Before, each one was heard only once after the start of the game
  (`host/dsound.c`).
- GodsWar Native 0.8.24: game files from client 1.5.43 on hide a newcomer until its own clothes are on and spread a crowd themselves. Native
  notices this, leaves both to them and passes `fast_dress=0` and `crowd_spread=0` on (`host/dress.c`, `host/crowd.c`). With older game files
  Native still does both, with more time for parts after a slow picture.
- GodsWar Native 0.8.22: a crowd that appears at once comes in over several pictures instead of all in one (`host/crowd.c`); messages keep
  the server's order. The player's own hits can show up to about 1.2 s late while a crowd fills in. `crowd_spread=0` in settings.ini gives the old
  behaviour. Test hooks no longer lose the program's place when another thread stops the emulator.
- GodsWar Native 0.8.20: people who come into view no longer wear another character's hair, clothes or weapon for a moment (`host/dress.c`).
  The game's own queue of parts gets more time per frame while somebody waits, and a newcomer's body stays unseen until its own parts are
  on, for 1.5 seconds at most. `fast_dress=0` in settings.ini gives the old behaviour.
- GodsWar Native 0.8.18: smoother with many players around. The models' bone and corner maths is done by the program itself, and
  drawing is handed to a second processor core (`GW_FASTBONES=0`, `GW_FASTVTX=0`, `GW_DRAWTHREAD=0` switch each off). When a crowd
  arrives, the picture stops for less than a second instead of up to five: known models are read by the program itself
  (`GW_FASTX=0` switches it off). More of the drawing runs on the graphics chip, see-through trees have smooth edges, windows stay
  on screen after a smaller resize, a second download can carry sharper pictures (yours; ours are not included), and the app
  carries the GPL text with a menu item for it. (Versions 0.8.14 and 0.8.16 were not released on their own.)
- GodsWar Native 0.8.18 also reads controllers (`host/pad_mac.m`; PlayStation, Xbox and others that macOS knows). It only tells the
  game what is held down; what the buttons do is part of our client from 1.5.39 on, which is not in this repository.
- GodsWar Native 0.8.12 (was 0.7.0): drawn with Metal, sharp letters and interface at any window size, free window resizing,
  settings that follow the account, fewer crashes. The updater inside the app is included now.
- Server, editor and sign-up site are unchanged since 9 December. That site has no settings sync yet, so the launcher and Native leave it off when you build them with this copy.
- `wine-desktop/` is new: our change to Wine in the GodsWar Mac app (LGPL).

## 2026-11-11 (one-click setup, current server)
- Server and editor updated to the current development tree (schema migrations through 2026-11-06,
  loot paging, chat-box routing, pet net capture and more; new schema steps apply on first start).
- `setup.sh` rewritten: native install on Ubuntu/Debian for a VPS or this computer (PostgreSQL 17, .NET SDK,
  systemd services, Caddy HTTPS sign-up site, ufw), macOS through Homebrew, or Docker Compose. Generates all
  secrets into root-only files, keeps them and the database on re-runs, has `--dry-run`, `--yes` and
  `--config` for automation.
- Sign-up site: optional mail through Resend (address confirmation, password reset); sender and key are
  your own settings, mail stays off without them.

## 2026-11-04 (Stage 2 and 3)
- Added: player trade and stalls, bind-on-equip, party kill-quest and EXP sharing, class change, north
  quest givers, Parnassus, forge equipment compounding, mentor system with B-Gold rewards, guild
  building and quest rules, training ground (generated spawns) and the Lost Book chain.
- The code is included. Most of it is switched off by default: the reference server turns them on
  with environment variables (for example `GODSWAR_MENTOR=1`, `GODSWAR_FORGE_EQUIP_COMPOUND=1`,
  `GODSWAR_PARNASSUS=1`, `GODSWAR_NORTH_QUESTS=1`) and hot rates in `server_rates`
  (`guild.building_rules`, `guild.quest_rules`, `instance.training_ground_entry`, `event.lost_book`,
  the trade and stall keys). The setup script does not set them; read the source for each switch.

## 2026-11-04 (R3)
- Server updated to the R3 release: quest release 2026-11 with north quest givers, monster skill
  presentation and melee reach fixes, skill refusal notices, unique GM NPC keys per map, Turret skill.
  Pan's Labyrinth, professions (`/craft`), sigil fixed damage and holiday drop windows are included
  but switched off by default.
- Protocol checks that need development-repository files not in this package now report SKIP.

## First release
- First public release: server, editor, sign-up site, launcher, guided `setup.sh` (local or VPS).
- `GODSWAR_EDITION=classic|reborn` switches the gear limits (10/12 or 20/25).
- Baseline game database with all content and no players.
