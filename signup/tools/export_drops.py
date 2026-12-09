#!/usr/bin/env python3
"""export_drops.py - the public "who drops what" list for the player site (/drops).

Read-only. Runs on the VPS after each release (Development/build/release/README.md, "Every release"):

    sudo python3 -I ~/signup/tools/export_drops.py --out /var/lib/gwsignup/drops

1. Reads every drop source from the game database with the editor's own drop browser (editor modules/drops.py
   index(), the editor code at --editor, read-only psql: reborn.Reborn(writable=False)).
2. Works out the per-kill odds with the editor's own rule (editor static/modules/drops.js GW.dropsBuild, run with
   node via drops_build.cjs), so the site and the editor never disagree.
3. Keeps only what players can meet: monsters that really spawn (published spawns and enabled world spawns; disabled
   spawns are already gone), on maps outside the GM / test / arena sections, minus the admin hide list
   (signup/data/drops-hidden.json). Season and "any monster" drops become one line per item.
4. Writes <out>/drops-data.js (window.GW_DROPS = {...}; a script, because the site's CSP has no connect-src) and
   <out>/drops-icons.png (only the icons the list uses, cut from the editor's catalog-icons.png; no Pillow needed).

The site serves both from GWSIGNUP_DROPS_DIR at /drops/data.js and /drops/icons.png, and shows /drops only when
that setting is present (off by default: the page goes live only on the admin's yes).

Offline / tests: --index FILE uses a saved index JSON instead of the database; --save-index FILE keeps the one read.
"""
import argparse
import datetime
import json
import os
import re
import struct
import subprocess
import sys
import tempfile
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
SITE = os.path.dirname(HERE)
DEFAULT_EDITOR = "/opt/gweditor/tools/gwadmin-web"
DEFAULT_HIDDEN = os.path.join(SITE, "data", "drops-hidden.json")
TILE, PER_ROW = 36, 64            # catalog-icons.png: 36 x 36 tiles, 64 per row (editor build_origin_catalog.py)
OUT_PER_ROW = 32

RANKS = ("normal", "elite", "boss", "world_boss")
# Specials rolled for every monster on whole maps: one line per item instead of one per monster
# (editor modules/drops.py SPECIALS "who").
AREA_WHO = {"everyone": "Any monster", "maps_11_13": "Any monster", "maps_2_4": "Any monster"}
AREA_MAPS = {"everyone": [], "maps_11_13": [11, 13], "maps_2_4": [2, 4]}      # the server's map ids (SeasonalEvents)
RARITY = ("plain", "fixed", "rolled", "rare")
KIND = {"consume item": "Consumable", "weapon": "Weapon", "armor": "Armour", "material": "Material"}
NAME_TAG = re.compile(r"^\s*\[(?:e|elite|boss|pet)\]\s*", re.I)    # "[Elite]Hakaar" -> "Hakaar" (the page shows the rank)


def clean_name(name):
    return NAME_TAG.sub("", str(name or "")).strip() or str(name or "")


# --------------------------------------------------------------------------- 1. read the drop sources
def read_index(editor, psql, db):
    """editor modules/drops.py index() against the database, read-only."""
    editor = os.path.realpath(editor)
    sys.path.insert(0, editor)
    import reborn                                          # noqa: E402  (editor/reborn.py)
    from modules import common, drops                      # noqa: E402

    class Ctx:                                             # the bits of common.Ctx that index() uses
        def __init__(self):
            self.rb = reborn.Reborn(psql_cmd=psql, db=db, writable=False)
            self.catalog = common.CATALOG

        def need_rb(self):
            return self.rb

    ctx = Ctx()
    index = drops.index(ctx)
    # names of items the editor catalogue lacks (our own client releases add items): the game's item_templates
    index["item_templates"] = ctx.rb.pg.json(
        "(SELECT coalesce(json_object_agg(id, json_build_array(display_name, kind, min_level)), '{}') FROM item_templates)")
    return index


def run_build(index, drops_js, node="node"):
    p = subprocess.run([node, os.path.join(HERE, "drops_build.cjs"), drops_js], input=json.dumps(index).encode(),
                       capture_output=True, timeout=300)
    if p.returncode:
        raise SystemExit("drops_build.cjs failed: %s" % p.stderr.decode(errors="replace")[:500])
    return json.loads(p.stdout)


# --------------------------------------------------------------------------- 2. what players can see
def load_hidden(path):
    h = {"sections": ["other", "arena"], "maps": [], "monsters": [], "items": [], "specials": []}
    if path and os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            got = json.load(f)
        for k in h:
            if k in got:
                h[k] = list(got[k])
    out = {k: {str(x) for x in v} for k, v in h.items()}
    out["show_maps"] = {str(k): v for k, v in ((got.get("show_maps") or {}) if path and os.path.exists(path) else {}).items()}
    return out


def odds_text(bp, qty="1"):
    """Per-kill chance in plain words. bp = basis points per kill (10000 = every kill)."""
    many = qty not in ("1", "1-1", "")
    if bp >= 10000:
        return "every kill" + (" (%s)" % qty if many else "")
    if bp <= 0:
        return "never"
    p = bp / 10000.0
    if p >= 0.5:
        return "%d%% of kills" % min(99, round(p * 100))      # only bp 10000 is "every kill"
    n = 1 / p
    if n < 10:
        r = round(n, 1)
        s = ("%.1f" % r).rstrip("0").rstrip(".")
    else:
        digits = len(str(int(n))) - 2
        r = int(round(n, -digits))
        s = "{:,}".format(r)
    return "about 1 in %s kills" % s


def collapse(rows, index, catalog_items, hidden):
    """editor drop rows -> the public list: items, monsters, maps, and compact source rows."""
    mons = {m["key"]: m for m in index["monsters"]}
    maps = dict(index.get("maps") or {})
    for mid, v in (hidden.get("show_maps") or {}).items():      # admin override: a live map the editor files as other
        maps[mid] = dict(maps.get(mid) or {}, **v)
    specials = {s["key"]: s for s in index.get("specials") or []}
    special_of = {}
    for s in specials.values():
        for i in s.get("items") or []:
            special_of.setdefault(int(i), []).append(s)
    sec_of = lambda mid: (maps.get(str(mid)) or {}).get("section") or "other"
    templates = index.get("item_templates") or {}

    out_items, out_mons, out_maps = {}, {}, {}
    lines = {}                         # (item, monster|area, src, bp, qty, season) -> set of maps (+ levels)
    for r in rows:
        item = int(r["item"])
        if str(item) in hidden["items"] or not r.get("bp"):
            continue
        src = r["src"]
        sp = None
        if src in ("special", "season"):
            sp = next((s for s in special_of.get(item, []) if r["note"].startswith(s["name"] + ":")), None)
            if sp and sp["key"] in hidden["specials"]:
                continue
        season = (sp or {}).get("season") or None
        if src == "medusa":
            mid = None
        else:
            mid = r.get("map")
            if mid is None or str(mid) in hidden["maps"] or sec_of(mid) in hidden["sections"]:
                continue
            m = mons.get(r["key"])
            # only monsters that really spawn there (the editor also lists a catalogue monster's home map)
            if not m or str(mid) not in (m.get("per_map") or {}):
                continue
        if r["key"] in hidden["monsters"] or r["key"].split(":", 1)[-1] in hidden["monsters"]:
            continue
        note = r.get("note") or ""
        window = note.split("only during ", 1)[1].split(";")[0].strip() if "only during " in note else None
        if sp and sp.get("who") in AREA_WHO:
            who = "@" + sp["who"]
        else:
            who = r["key"]
            if src == "medusa":   # one entry per difficulty: the editor keys all three the same, only the name differs
                diff = re.search(r"Medusa Island, (\w+) difficulty", note)
                who += ":" + (diff.group(1) if diff else "?")
            if who not in out_mons:
                if src == "medusa":   # the editor ranks Medusa monsters by "boss" only; the alias says elite too
                    alias = who.split(":")[1].lower()
                    rank = "boss" if "boss" in alias else "elite" if alias.startswith("elite") else "normal"
                    out_mons[who] = {"n": clean_name(r["name"]), "r": rank, "s": "instance"}
                else:
                    m = mons[who]
                    out_mons[who] = {"n": clean_name(m["name"]), "r": r.get("rank") or "normal", "s": m.get("section") or "other"}
        for m_id in ([mid] if mid is not None else []) + (AREA_MAPS.get(who[1:], []) if who.startswith("@") else []):
            if str(m_id) not in out_maps:
                info = maps.get(str(m_id)) or {}
                out_maps[str(m_id)] = {"n": (info.get("name") or ("Map %s" % m_id)).replace("_", " "), "s": sec_of(m_id)}
        key = (item, who, src, int(r["bp"]), str(r.get("qty") or "1"), season or window or "", r.get("rarity") or "plain")
        e = lines.setdefault(key, {"maps": set(), "lv": [None, None]})
        if mid is not None and not who.startswith("@"):
            e["maps"].add(int(mid))
        if not who.startswith("@"):
            for v, i, f in ((r.get("lvmin"), 0, min), (r.get("lvmax"), 1, max)):
                if v is not None:
                    e["lv"][i] = v if e["lv"][i] is None else f(e["lv"][i], v)
        if item not in out_items:
            c = catalog_items.get(str(item)) or {}
            tp = templates.get(str(item)) or [None, None, None]
            out_items[item] = {"n": c.get("name") or tp[0] or ("Item %d" % item), "sp": c.get("sprite"),
                               "c": c.get("category") or c.get("kind") or KIND.get(tp[1] or "", ""),
                               "lv": c.get("playlv") or c.get("minlv") or tp[2]}

    out_lines = []
    for (item, who, src, bp, qty, when, rarity), e in lines.items():
        row = {"i": item, "m": who, "bp": bp, "o": odds_text(bp, qty), "q": qty, "ra": rarity,
               "mp": sorted(e["maps"]) if not who.startswith("@") else AREA_MAPS[who[1:]], "l": e["lv"]}
        if src == "medusa":
            row["x"] = "Medusa Island"
        if when:
            row["w"] = when
        if who.startswith("@"):
            row["a"] = AREA_WHO[who[1:]]
        out_lines.append(row)
    out_lines.sort(key=lambda x: (x["i"], -x["bp"], x["m"]))
    return out_items, out_mons, out_maps, out_lines


# --------------------------------------------------------------------------- 3. icons (pure-python PNG cut)
def _png_read(path):
    with open(path, "rb") as f:
        data = f.read()
    assert data[:8] == b"\x89PNG\r\n\x1a\n", "not a PNG"
    pos, idat, w = 8, [], None
    while pos < len(data):
        n, kind = struct.unpack(">I4s", data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + n]
        if kind == b"IHDR":
            w, h, depth, ctype, _, _, inter = struct.unpack(">IIBBBBB", body)
            if depth != 8 or ctype != 6 or inter:
                raise SystemExit("catalog-icons.png: expected 8-bit RGBA, not interlaced")
        elif kind == b"IDAT":
            idat.append(body)
        pos += 12 + n
    raw, bpp, stride = zlib.decompress(b"".join(idat)), 4, w * 4
    rows, prev = [], bytearray(stride)
    for y in range(h):
        f, line = raw[y * (stride + 1)], bytearray(raw[y * (stride + 1) + 1:(y + 1) * (stride + 1)])
        if f == 1:
            for x in range(bpp, stride):
                line[x] = (line[x] + line[x - bpp]) & 255
        elif f == 2:
            for x in range(stride):
                line[x] = (line[x] + prev[x]) & 255
        elif f == 3:
            for x in range(stride):
                line[x] = (line[x] + ((line[x - bpp] if x >= bpp else 0) + prev[x]) // 2) & 255
        elif f == 4:
            for x in range(stride):
                a = line[x - bpp] if x >= bpp else 0
                b, c = prev[x], (prev[x - bpp] if x >= bpp else 0)
                pa, pb, pc = abs(b - c), abs(a - c), abs(a + b - 2 * c)
                line[x] = (line[x] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        rows.append(line)
        prev = line
    return w, h, rows


def _png_write(path, w, h, rows):
    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xffffffff)
    raw = b"".join(b"\x00" + bytes(r) for r in rows)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def cut_icons(atlas, sprites, out_png):
    """sprites (tile numbers in `atlas`, or (atlas path, tile) pairs) -> {sprite: new index}; writes a small atlas
    with only those tiles (36 x 36, 64 per row in every source)."""
    want = sorted({(atlas, int(s)) if not isinstance(s, tuple) else (s[0], int(s[1])) for s in sprites if s is not None
                   and not (isinstance(s, tuple) and s[1] is None)})
    if not want:
        return {}
    srcs = {}
    n_rows = (len(want) + OUT_PER_ROW - 1) // OUT_PER_ROW
    ow, oh = OUT_PER_ROW * TILE, n_rows * TILE
    out = [bytearray(ow * 4) for _ in range(oh)]
    remap, k = {}, 0
    for path, s in want:
        if path not in srcs:
            srcs[path] = _png_read(path) if path and os.path.exists(path) else (0, 0, [])
        w, h, rows = srcs[path]
        sx, sy = (s % PER_ROW) * TILE, (s // PER_ROW) * TILE
        if sy + TILE > h or sx + TILE > w:
            continue
        dx, dy = (k % OUT_PER_ROW) * TILE, (k // OUT_PER_ROW) * TILE
        for y in range(TILE):
            out[dy + y][dx * 4:(dx + TILE) * 4] = rows[sy + y][sx * 4:(sx + TILE) * 4]
        remap[s if path == atlas else (path, s)] = k
        k += 1
    used_h = max(1, (k + OUT_PER_ROW - 1) // OUT_PER_ROW) * TILE      # tiles that could not be cut leave no gap
    _png_write(out_png, ow, used_h, out[:used_h])
    return remap


# --------------------------------------------------------------------------- 4. write
EXTRA_PNG = os.path.join(SITE, "data", "drops-extra-icons.png")
EXTRA_JSON = os.path.join(SITE, "data", "drops-extra-icons.json")


def write(out_dir, payload, icons_src, sprites=None):
    """sprites: unused (kept for callers); each item's own sprite, or its tile in the extra sheet, is used."""
    os.makedirs(out_dir, exist_ok=True)
    fd, tmp_png = tempfile.mkstemp(dir=out_dir, suffix=".png.tmp")
    os.close(fd)
    extra = {}
    if os.path.exists(EXTRA_JSON):
        with open(EXTRA_JSON, encoding="utf-8") as f:
            extra = json.load(f).get("tiles") or {}
    keys = {}
    for iid, it in payload["items"].items():
        sp = it.pop("sp", None)
        keys[iid] = sp if sp is not None else ((EXTRA_PNG, extra[iid]) if iid in extra else None)
    remap = cut_icons(icons_src if icons_src and os.path.exists(icons_src) else None, list(keys.values()), tmp_png)
    for iid, it in payload["items"].items():
        it["ic"] = remap.get(keys[iid])
    payload["icon_tile"], payload["icon_per_row"] = TILE, OUT_PER_ROW
    if unchanged(out_dir, payload, tmp_png):
        os.unlink(tmp_png)
        return 0
    js = "window.GW_DROPS = " + json.dumps(payload, separators=(",", ":"), ensure_ascii=False, sort_keys=True) + ";\n"
    fd, tmp_js = tempfile.mkstemp(dir=out_dir, suffix=".js.tmp")
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        f.write(js)
    for tmp, name in ((tmp_js, "drops-data.js"), (tmp_png, "drops-icons.png")):
        os.chmod(tmp, 0o644)
        if os.path.getsize(tmp):
            os.replace(tmp, os.path.join(out_dir, name))
        else:
            os.unlink(tmp)
    return len(js)


def unchanged(out_dir, payload, new_png):
    """True when the list and icons are what is already published (the time stamp aside), so a refresh every few
    minutes leaves the files, their ETag and the "List updated" date alone until something really changed."""
    try:
        with open(os.path.join(out_dir, "drops-data.js"), encoding="utf-8") as f:
            old = json.loads(f.read().strip()[len("window.GW_DROPS = "):].rstrip(";"))
        with open(os.path.join(out_dir, "drops-icons.png"), "rb") as f:
            old_png = f.read()
        with open(new_png, "rb") as f:
            same_png = f.read() == old_png
    except (OSError, ValueError):
        return False
    old.pop("generated", None)
    new = dict(payload)
    new.pop("generated", None)
    return same_png and json.loads(json.dumps(new, sort_keys=True)) == old


def build_payload(index, rows, catalog_items, hidden, when=None):
    items, mons, maps, lines = collapse(rows, index, catalog_items, hidden)
    rates = index.get("rates") or {}
    return {"generated": when or datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%d %H:%M UTC"),
            "drop_rate": rates.get("drop.chance", 1), "items": {str(k): v for k, v in items.items()},
            "monsters": mons, "maps": maps, "lines": lines}


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--out", required=True, help="folder for drops-data.js and drops-icons.png")
    ap.add_argument("--editor", default=DEFAULT_EDITOR, help="the editor code (gwadmin-web) to read with")
    ap.add_argument("--drops-js", help="drops.js to compute with (default: <editor>/static/modules/drops.js)")
    ap.add_argument("--psql", default="sudo -n -u postgres psql")
    ap.add_argument("--db", default="godswar")
    ap.add_argument("--hidden", default=DEFAULT_HIDDEN)
    ap.add_argument("--index", help="use this saved index JSON instead of the database")
    ap.add_argument("--save-index", help="also save the index JSON read from the database here")
    ap.add_argument("--node", default="node")
    a = ap.parse_args(argv)
    if a.index:
        with open(a.index, encoding="utf-8") as f:
            index = json.load(f)
    else:
        index = read_index(a.editor, a.psql, a.db)
        if a.save_index:
            with open(a.save_index, "w", encoding="utf-8") as f:
                json.dump(index, f)
    rows = run_build(index, a.drops_js or os.path.join(a.editor, "static", "modules", "drops.js"), a.node)
    with open(os.path.join(a.editor, "catalog-origin", "items.json"), encoding="utf-8") as f:
        catalog_items = json.load(f)
    payload = build_payload(index, rows, catalog_items, load_hidden(a.hidden))
    size = write(a.out, payload, os.path.join(a.editor, "static", "catalog-icons.png"))
    if not size:
        print("drops: unchanged (%d lines) -> %s" % (len(payload["lines"]), a.out))
        return
    print("drops: %d lines, %d items, %d monsters, %d maps; drops-data.js %d KB -> %s" % (
        len(payload["lines"]), len(payload["items"]), len(payload["monsters"]), len(payload["maps"]), size // 1024, a.out))


if __name__ == "__main__":
    main()
