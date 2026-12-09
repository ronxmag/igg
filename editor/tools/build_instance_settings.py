#!/usr/bin/env python3
"""Rebuild editor/data/instances-settings.json from the B10 catalogue of changeable settings.

    python3 -I editor/tools/build_instance_settings.py [path/to/B10-catalogue.json]

Keeps only the rows about instances, battlefields, timed events, respawn and corpses, with the fields the
Instances & events view shows (modules/_hub_instances.py SETTINGS_HOOK). Default source:
Development/admin-requests-2026-12-08/B10-catalogue.json beside the repo.
"""
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
EDITOR = os.path.dirname(HERE)
DEFAULT = os.path.join(os.path.dirname(os.path.dirname(EDITOR)), "Development", "admin-requests-2026-12-08", "B10-catalogue.json")
OUT = os.path.join(EDITOR, "data", "instances-settings.json")
WORDS = ("medusa", "atlantis", "wonderland", "harbor", "bay under", "training", "hercules", "warrior", "titan", "hemlock",
         "corpse", "respawn", "pindus", "nimini", "ni mini", "battlefield", "lelantine", "sanctum", "mycenae", "spy",
         "treasure land", "troy", "world_boss", "world boss", "zeus", "season", "instance", "event.")
KEEP = ("id", "area", "system", "layer", "key", "what", "where", "applies", "value", "expose", "expose_note", "editor_today")


def main(src):
    with open(src, encoding="utf-8") as f:
        rows = json.load(f)
    out = []
    for r in rows:
        text = " ".join(str(r.get(k) or "") for k in ("key", "what", "area")).lower()
        if any(w in text for w in WORDS) and r.get("layer") not in ("config / env (systemd drop-in)",):
            out.append({k: r.get(k) for k in KEEP})
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump({"source": "B10 catalogue (editor overhaul, 8 Dec 2026)", "rows": out}, f, indent=0, ensure_ascii=False)
    print("%d rows -> %s" % (len(out), OUT))


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else DEFAULT)
