#!/usr/bin/env python3
"""editor/tools/build_looks.py - B8: prebuild the 3D hair / face previews of the Character page into
GW_GRAPHICS_OUT/models/looks/ (modules/_character_look3d.py), for a server without the game client (the VPS).
Run on the Mac (needs the client, Client-Mods and Pillow); then copy GW_GRAPHICS_OUT/models/looks/ to the server's
GW_GRAPHICS_OUT. Already built files are kept.

    python3 -I editor/tools/build_looks.py [--all] [--sets old,new] [--genders male,female] [--faces 0,1,2,3,4] [--dry-run]

Default (the disk budget): every hair with face 0 plus every face with the set's first hair = ~395 looks, about
100 MB. On a server without the client a missing pair is shown as the nearest of these (same hair, face 0), with a
note. --all = every hair with every face of both sets, 1,875 looks, about 500 MB. Sizes (8 Dec 2026): ~200 KB
(old set) to ~320 KB (new set) per look.
"""
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
from modules import _character_identity as CI  # noqa: E402
from modules import _character_look3d as LOOK  # noqa: E402


def arg(name, default):
    if name in sys.argv:
        return sys.argv[sys.argv.index(name) + 1].split(",")
    return default


def main():
    sets = arg("--sets", ["old", "new"])
    genders = arg("--genders", ["male", "female"])
    faces = [int(x) for x in arg("--faces", [str(f) for f in CI.FACES] if "--all" in sys.argv else ["0"])]
    dry = "--dry-run" in sys.argv
    if not LOOK.can_build() and not dry:
        sys.exit("the game client / Client-Mods are not here (GW_CLIENT, GW_CLIENT_MODS)")
    jobs = []
    for s in sets:
        for g in genders:
            for hair in CI.HAIR[s][g]:
                for f in faces:
                    jobs.append((s, g, hair, f))
            for f in CI.FACES:                      # every face at least once (with hair 0), even with --faces 0
                if f not in faces:
                    jobs.append((s, g, CI.HAIR[s][g][0], f))
    print("%d looks" % len(jobs))
    if dry:
        return
    t0, built, total, errs = time.time(), 0, 0, 0
    for n, (s, g, hair, f) in enumerate(jobs, 1):
        try:
            _rel, p, now = LOOK.get(s, g, hair, f)
            built += now
            total += os.path.getsize(p)
        except Exception as e:  # noqa: BLE001 - report and continue
            errs += 1
            print("FAIL %s %s hair %d face %d: %s" % (s, g, hair, f, e))
        if n % 50 == 0:
            print("  %d/%d  %.0f s" % (n, len(jobs), time.time() - t0))
    print("done: %d built now, %d errors, %.1f MB in %s" % (built, errs, total / 1e6,
                                                          os.path.join(LOOK._g().OUT, "models", "looks")))


if __name__ == "__main__":
    main()
