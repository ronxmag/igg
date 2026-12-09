"""modules/_test_build.py - the monster workbench's test character (MONSTERS-SPEC step 4; the admin 25 Nov: "a fictitious
character build in the curve view: level, all TP at a level, gear with best stats assigned, and the ability to spread
values across stats").

The NUMBERS are never computed here: the build is sent to the game server's POST /admin/character/stats-preview, which
runs the server's own stat calculation on throw-away copies (nothing is written) - so a test character has exactly the HP,
defence, absorb, attack, hit and crit the game would give it. This file only assembles the build the way the editor's own
tools do it:
  * gear: gear_presets.loadout_pick (the best item the class can wear at that level in every worn slot, weapon included),
    at one quality and grade; the ordinary stats are gear_presets.attributes (the legal families of each piece, best first,
    values at the grade); holy stones are gear_presets.stone_rows (heated / cooled slots, level 1-10);
  * talents: every talent of the class at one rank, left out when its prerequisite needs a higher rank (as the maxer does);
  * "spread values" (decision eo6 default): per slot, which ordinary stats and how many holy stones; per talent, its rank.
The W23 "typical character" (Superior gear, grade 1, no stats, stones or talents) comes out exactly as
tools/monster-damage/audit.Typical (rig gate tools/monster-workbench/w23_vs_server.py). A test character has no pet.
"""
import json
import os
import re
import time
import urllib.error
import urllib.request

from . import common, gear_presets as GP, gearstats as G, inventory as INV
from .common import Bad

CLASS_NAMES = common.CLASS_NAMES     # 2 = Priest, 3 = Mage (as the game)
PRESETS = {
    "w23": {"title": "Typical character (armour only, no weapon)", "why": "The character the monster-damage review assumed: the most "
            "defensive armour the class can wear, Superior quality, grade +1 (nothing added), no weapon, no added stats, no holy "
            "stones, no talents.",
            "quality": 5, "grade": 1, "stats": 0, "stones": 0, "stone_level": 10, "talent_rank": 0, "pick": "defence"},
    "mystic12": {"title": "Mystic +12, well geared", "why": "Top gear of the original game: Mystic quality, grade +12, "
                 "four of the best stats each piece allows, two level-10 holy stones, talents at rank 60 (the most the game client shows).",
                 "quality": 10, "grade": 12, "stats": 4, "stones": 2, "stone_level": 10, "talent_rank": 60, "pick": "best"},
}
BUILD_DIR = "test-builds"
# how each worn slot's item is chosen: "best" = the editor's gear tools (highest-level item the class can wear, weapon
# included); "defence" = the W23 typical character (best defence score, no weapon), exactly as tools/monster-damage/audit.Typical
PICKS = {"best": "Best item for the level (weapon included)", "defence": "Most defensive armour, no weapon (the typical character)"}


def options(b):
    b = b if isinstance(b, dict) else {}
    o = {"profession": common.to_int(b.get("profession", 0), 0, 3, "class"),
         "level": common.to_int(b.get("level", 150), 1, 200, "level"),
         "quality": common.to_int(b.get("quality", 10), 1, 20, "quality"),
         "grade": common.to_int(b.get("grade", 12), 1, 25, "grade"),
         "stats": common.to_int(b.get("stats", 4), 0, 5, "added stats per piece"),
         "stones": common.to_int(b.get("stones", 0), 0, 4, "holy stones per piece"),
         "stone_level": common.to_int(b.get("stone_level", 10), 1, 10, "holy stone level"),
         "talent_rank": common.to_int(b.get("talent_rank", 0), 0, 100, "talent rank"),
         "pick": b.get("pick") if b.get("pick") in PICKS else "best"}
    # spread: per slot "stats": [family keys in order] and "stones": n; per talent "talents": {id: rank}
    spread = b.get("spread") or {}
    if not isinstance(spread, dict):
        raise Bad("spread must be an object")
    o["spread"] = {"slots": {int(k): v for k, v in (spread.get("slots") or {}).items()}, "talents": {int(k): int(v) for k, v in (spread.get("talents") or {}).items()}}
    return o


def _talents(ctx, profession):
    pub = ctx.rb.pg.json("(SELECT to_jsonb(revision) FROM gameplay_content_publication WHERE family = 'gameplay')")
    return ctx.rb.pg.json("""(SELECT coalesce(json_agg(json_build_object('id', id, 'name', name, 'prefix', prefix_id,
        'prefix_rank', required_prefix_rank, 'effect', effect_type, 'value', effect_value, 'percent', is_percent)
        ORDER BY tree_order, id), '[]') FROM gameplay_talent_definitions WHERE revision = %s AND class_id = %d)""" % (
        common.lit(pub), int(profession))) or []


def talent_ranks(talents, rank, override):
    """[[id, rank]] - every talent at `rank` (or its own spread rank), left out when its prerequisite needs more."""
    out, have = [], {}
    for t in talents:
        r = int(override.get(int(t["id"]), rank))
        if r <= 0:
            continue
        pre = int(t.get("prefix") or 0)
        if pre and (int(t.get("prefix_rank") or 0) > have.get(pre, 0)):
            continue
        have[int(t["id"])] = r
        out.append([int(t["id"]), r])
    return out


def _defence_picks(ctx, profession, level, quality):
    """audit.Typical's choice: per armour slot (no weapon, no GM items) the best pd + md + 2 x absorbs + HP / 10 at the
    quality; the ring counts in both ring slots."""
    rows = ctx.rb.pg.json("""(SELECT coalesce(json_agg(i), '[]') FROM (SELECT id, equipment_slot AS slot, class_ids, min_level,
        display_name AS name, stats->>'Defence' AS pd, stats->>'MagicRec' AS md, stats->>'InjureImbibe' AS ab,
        stats->>'PhysicalDamageAbsorb' AS pab, stats->>'MagicDamageAbsorb' AS mab, stats->>'MaxHP' AS hp
        FROM official_item_template_content WHERE equipment_slot BETWEEN 0 AND 11 AND equipment_slot <> 10
        AND kind <> 'consume item' AND display_name NOT LIKE 'GM %%' AND min_level IS NOT NULL) i)""".replace("%%", "%")) or []

    def v(x):
        if not x:
            return 0.0
        a = str(x).split(",")
        try:
            return float(a[min(quality, len(a)) - 1] or 0)
        except ValueError:
            return 0.0
    best = {}
    for g in rows:
        if g["min_level"] > level or profession not in (g["class_ids"] or []):
            continue
        score = v(g["pd"]) + v(g["md"]) + 2 * (v(g["ab"]) + v(g["pab"]) + v(g["mab"])) + v(g["hp"]) / 10
        if g["slot"] not in best or score > best[g["slot"]][0]:
            best[g["slot"]] = (score, g)
    out = {}
    for slot, (_, g) in best.items():
        for s in ([8, 9] if slot == 8 else [slot]):
            out[s] = {"id": g["id"], "name": g["name"]}
    return out


def gear(ctx, o):
    """The worn set: [{slot, name, sprite, row (character_items fields the server merges), stats, stones}]."""
    magical = o["profession"] in GP.MAGICAL
    picks = (_defence_picks(ctx, o["profession"], o["level"], o["quality"]) if o["pick"] == "defence"
             else GP.loadout_pick(common.CATALOG.file("items"), o["profession"], o["level"]))
    balance = INV._balance(ctx.rb) if o["stones"] or any((v or {}).get("stones") for v in o["spread"]["slots"].values()) else None
    out = []
    for slot in range(12):
        e = picks.get(slot)
        if not e:
            continue
        entry = G._item(ctx, int(e["id"])) or e
        spread = o["spread"]["slots"].get(slot) or {}
        count = int(spread.get("stats", o["stats"]))
        stats = []
        for n in range(count, 0, -1):      # a piece with fewer legal stat families than asked takes what it has
            try:
                stats = GP.attributes(ctx, entry, magical, n, o["grade"])
                break
            except Bad:
                continue
        n_stones = int(spread.get("stones", o["stones"]))
        stones = GP.stone_rows(slot, magical, n_stones, balance, o["stone_level"]) if n_stones else []
        row = {"slot_index": slot, "prop_id": int(e["id"]), "item_quality": o["quality"], "item_grade": o["grade"],
               "holy_socket_count": n_stones}
        for n, s in enumerate(stats, 1):
            row["attribute%d" % n] = s["id"]
            row["attribute_level%d" % n] = s.get("level")
        for n, s in enumerate(stones, 1):
            row["holy_socket%d_effect_id" % n] = s["effect"]
            row["holy_socket%d_level" % n] = s["level"]
            if n <= 4:
                row["holy_socket%d_value" % n] = s["value"]
        out.append({"slot": slot, "slot_name": INV.SLOTS[slot][0], "name": entry.get("name") or e.get("name"), "sprite": entry.get("sprite"),
                    "item": int(e["id"]), "stats": [{"name": s["name"], "text": _shown(s["value"], s["percent"], 100)} for s in stats],
                    "stones": [{"name": s["name"], "text": _shown(s["value"], s["percent"], 0.01)} for s in stones], "row": row})
    return out


def _shown(value, percent, factor):
    """'+8.6%' / '+5%' / '+120': added-stat percents are fractions (0.086), holy-stone percents hundredths (500 = 5%)."""
    try:
        v = float(value)
    except (TypeError, ValueError):
        return str(value)
    if percent:
        v = round(v * factor, 2)
        return "+%s%%" % (int(v) if v == int(v) else v)
    return "+{:,}".format(int(v)) if v == int(v) else "+%s" % v


def base_character(ctx, profession):
    """Any character of the class whose rows the server copies as a shape (the build itself is neutral)."""
    name = ctx.rb.pg.json("(SELECT to_jsonb(name) FROM character_base WHERE profession = %d AND lifecycle_state = 'active' "
                          "ORDER BY fighter_job_lv, id LIMIT 1)" % int(profession))
    if not name:
        name = ctx.rb.pg.json("(SELECT to_jsonb(name) FROM character_base WHERE lifecycle_state = 'active' ORDER BY id LIMIT 1)")
    if not name:
        raise Bad("the database has no character to copy a shape from")
    return name


def compute(ctx, b):
    """The build's exact stats from the game server, with the gear and talents that produced them."""
    o = options(b)
    talents = _talents(ctx, o["profession"])
    ranks = talent_ranks(talents, o["talent_rank"], o["spread"]["talents"])
    worn = gear(ctx, o)
    rows = [w["row"] for w in worn]
    columns = sorted({k for r in rows for k in r}, key=lambda k: (k != "slot_index", k))
    body = {"actor": "web:curves:test-build", "character": base_character(ctx, o["profession"]), "mode": "build",
            "profession": o["profession"], "level": o["level"], "talents": ranks,
            "equipment_columns": columns, "equipment": [[r.get(c) for c in columns] for r in rows]}
    port = common.mgmt_port(ctx.app)
    if not port:
        raise Bad("no game server to ask: the test character's numbers come from the game server's own calculation")
    st, doc = _post(port, "/admin/character/stats-preview", body)
    if st != 200 or not isinstance(doc, dict) or not doc.get("ok"):
        msg = (doc.get("message") or doc.get("error")) if isinstance(doc, dict) else doc
        msg = msg or "HTTP %s %s" % (st, str(doc)[:200])
        if st == 404 and "unknown admin route" in str(msg):
            msg = "this game server is too old for test characters (it needs the update with the test-character preview)"
        raise Bad("the game server could not work out the test character: %s" % msg)
    s = doc["stats"]
    stats = {"hp": s["maxHp"], "pd": s["physicalDefense"], "md": s["magicDefense"], "pabs": s["physicalFlatAbsorption"],
             "mabs": s["magicFlatAbsorption"], "dodge": s["dodge"], "crit_res": s["criticalResistance"],
             "pred": s["physicalDamageReduction"] / 100, "mred": s["magicDamageReduction"] / 100, "cred": s["criticalDamageReduction"] / 100,
             "pa": s["physicalAttack"], "ma": s["magicAttack"], "hit": s["hit"], "crit": s["critical"],
             "pbonus": s["physicalDamageBonus"], "mbonus": s["magicDamageBonus"], "ignore_pd": s["ignorePhysicalDefense"],
             "ignore_md": s["ignoreMagicDefense"], "crit_pct": s["criticalDamagePercent"], "crit_flat": s["criticalDamageFlat"],
             "papp": s.get("physicalAppendDamage", 0), "mapp": s.get("magicAppendDamage", 0),
             "interval": s["basicAttackIntervalMilliseconds"] / 1000, "damage_absorb": s["damageAbsorb"],
             "level": o["level"], "profession": o["profession"]}
    return {"options": o, "class": CLASS_NAMES[o["profession"]], "stats": stats, "raw": s, "gear": [dict(w, row=None) for w in worn],
            "talents": [{"id": t["id"], "name": t.get("name"), "rank": dict(ranks).get(int(t["id"]), 0)} for t in talents],
            "source": "Worked out by the game server itself for this made-up character (no pet, no buffs, no donator bonus)."}


def _compact(v):
    if isinstance(v, dict):
        return {k: _compact(x) for k, x in v.items() if x is not None}
    if isinstance(v, list):
        return [_compact(x) for x in v]      # positional: None stays
    return v


def _post(port, path, body):
    """common._http, but compact: the management port rejects a request whose first 4 KB hold more than the
    headers (431), so the build goes as column names + value arrays (a full Mystic build is about 2 KB).
    Read-only on the server side, so no staging capture point. Loopback only."""
    data = json.dumps(_compact(body), separators=(",", ":")).encode("utf-8")
    if len(data) > 3800:     # the management port's first read holds 4 KB, headers included
        raise Bad("this build is too big to send to the game server (%d bytes, at most 3,800)" % len(data))
    req = urllib.request.Request("http://127.0.0.1:%d%s" % (int(port), path), data=data, method="POST",
                                 headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=15.0) as r:
            raw, status = r.read(1_000_000).decode("utf-8", "replace"), r.status
    except urllib.error.HTTPError as e:
        raw, status = e.read(200_000).decode("utf-8", "replace"), e.code
    except (urllib.error.URLError, OSError) as e:
        raise Bad("the game server did not answer: %s" % getattr(e, "reason", e))
    try:
        return status, json.loads(raw)
    except ValueError:
        return status, raw


# ---- saved builds: JSON files next to the editor's backups (no database table, so no server release for them)
def _dir(ctx):
    d = os.path.join(os.path.dirname(ctx.app.changes_dir), BUILD_DIR)   # <backup_dir>/test-builds
    os.makedirs(d, exist_ok=True)
    return d


def _file(ctx, name):
    if not isinstance(name, str) or not re.fullmatch(r"[A-Za-z0-9 _\-+.]{1,48}", name):
        raise Bad("a build name is 1-48 letters, digits, spaces or - _ + .")
    return os.path.join(_dir(ctx), name.strip().replace(" ", "_") + ".json")


def save(ctx, name, b):
    o = options(b)
    with open(_file(ctx, name), "w", encoding="utf-8") as f:
        json.dump({"name": name, "saved": time.strftime("%Y-%m-%d %H:%M"), "build": dict(o, spread={"slots": {str(k): v for k, v in o["spread"]["slots"].items()},
                   "talents": {str(k): v for k, v in o["spread"]["talents"].items()}})}, f, indent=1)
    return listing(ctx)


def listing(ctx):
    out = []
    for fn in sorted(os.listdir(_dir(ctx))):
        if fn.endswith(".json"):
            try:
                with open(os.path.join(_dir(ctx), fn), encoding="utf-8") as f:
                    out.append(json.load(f))
            except (OSError, ValueError):
                continue
    return out


def delete(ctx, name):
    p = _file(ctx, name)
    if os.path.exists(p):
        os.remove(p)
    return listing(ctx)
