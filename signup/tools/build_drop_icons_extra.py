#!/usr/bin/env python3
"""build_drop_icons_extra.py - icons for items the editor's catalogue does not have yet (run on the Mac).

The editor's item catalogue (editor/catalog-origin/items.json + static/catalog-icons.png) was built from the Origin
client and lacks the items our own client releases added (Valour Laurel, Aether Crest, Olympian gems, skill-book
chests ... in Icon5.gwo). This cuts their 36 x 36 icons from a client build into
signup/data/drops-extra-icons.png (64 per row) and writes signup/data/drops-extra-icons.json {item id: tile}, which
tools/export_drops.py uses when the catalogue has no icon. Re-run after a client release that adds items:

    python3 -I signup/tools/build_drop_icons_extra.py <client folder with Localization/en_us/...>   (needs Pillow)
"""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
SITE = os.path.dirname(HERE)
REPO = os.path.dirname(SITE)
TILE, PER_ROW = 36, 64


def main():
    from PIL import Image
    client = os.path.realpath(sys.argv[1])
    xml_path = os.path.join(client, "Localization", "en_us", "Settings", "Sys", "ItemBaseAttribute.xml")
    raw = open(xml_path, "rb").read()
    text = None
    for enc in ("utf-8", "gb18030", "utf-16"):
        try:
            text = raw.decode(enc)
            break
        except UnicodeDecodeError:
            pass
    with open(os.path.join(REPO, "editor", "catalog-origin", "items.json"), encoding="utf-8") as f:
        known = {k for k, v in json.load(f).items() if v.get("sprite") is not None}
    want = []
    for tag in re.finditer(r"<[A-Za-z_][^>]*\bID=\"(\d+)\"[^>]*>", text):
        t = tag.group(0)
        iid = tag.group(1)
        tex, icon = re.search(r'\bTexture="([^"]+)"', t), re.search(r'\bIcon="(\d+),(\d+)"', t)
        if iid in known or not tex or not icon:
            continue
        want.append((int(iid), tex.group(1), int(icon.group(1)), int(icon.group(2))))
    atlases, tiles, out_map = {}, [], {}
    for iid, tex, x, y in sorted(want):
        path = os.path.join(client, tex.replace("./", "", 1).replace("\\", "/"))
        if path not in atlases:
            try:
                atlases[path] = Image.open(path).convert("RGBA")
            except OSError:
                atlases[path] = None
        im = atlases[path]
        if im is None or x + TILE > im.width or y + TILE > im.height:
            continue
        out_map[str(iid)] = len(tiles)
        tiles.append(im.crop((x, y, x + TILE, y + TILE)))
    rows = max(1, (len(tiles) + PER_ROW - 1) // PER_ROW)
    sheet = Image.new("RGBA", (PER_ROW * TILE, rows * TILE), (0, 0, 0, 0))
    for k, t in enumerate(tiles):
        sheet.paste(t, ((k % PER_ROW) * TILE, (k // PER_ROW) * TILE))
    sheet.save(os.path.join(SITE, "data", "drops-extra-icons.png"), optimize=True)
    with open(os.path.join(SITE, "data", "drops-extra-icons.json"), "w", encoding="utf-8") as f:
        json.dump({"_about": "item id -> tile in drops-extra-icons.png (36 x 36, 64 per row); built by "
                   "tools/build_drop_icons_extra.py from " + "/".join(client.rstrip("/").split("/")[-3:]),
                   "tiles": out_map}, f, indent=0, sort_keys=True)
    print("%d extra icons (%d items not in the editor catalogue)" % (len(tiles), len(want)))


if __name__ == "__main__":
    main()
