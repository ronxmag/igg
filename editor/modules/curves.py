"""modules/curves.py - Monster stats & curve (the monster workbench, MONSTERS-SPEC.md build step 2). Page: static/modules/curves.js.

the admin 2026-11-25: "Monster curves and sliders for every map, instances included ... one curve model everywhere."
Since W27 the GAME SERVER applies the curves itself, hot (public.monster_curves; server Application/World/MonsterCurves.cs):
  * a curve per map and stat (hp / attack / defence / ratings), [[level, percent]...], 100 = unchanged; a group curve
    (normal / elite / boss, Wonderland island1-8) replaces the map's "all" curve for that group;
  * spawn-row maps: HP at each monster's next respawn; attack / defence / ratings at the next hit;
  * Atlantis 205 and Wonderland 207 (monsters built in code): HP when a run's monsters are built, "attack" = the damage of
    every hit; Medusa 200 / 204: "attack" = the damage of every hit; Medusa HP is the rule's (medusa_monster_rules), so
    this page writes it there as stock x the HP curve (applies after a restart) and keeps the curve row as the record;
  * never scaled: any explicit GM value (gm_monster_attributes / gm_monster_spawn_edits: W23 / W25 step rows, generated
    rows such as north-scale, hand edits), the suggested low-level attack, the crit-resistance tuning, pets, the attack
    of passive monsters. The page shows each of those with where it comes from.
Nothing here bakes values into monster rows any more (the old "write the curve" route is gone). Saves go through
world._write (version guard, change log, Undo) and the staged layer (Next save), then POST /monsters/reload.
The maths is modules/_monster_curve_math.py, an exact copy of the server's (tests/test_monster_workbench_unit.py).
"""
import json
import os
import re
import struct

from . import common, world as W, _monster_sections as SEC, _monster_curve_math as CM, _staging as STG, _test_build as TB, _hand_edits as HE, _template_percent as TP
from .common import Bad, lit

M = common.module(
    "curves", "Monster stats & curve",
    icon={"sprite": 696},
    order=61,
    status="ready",
    description="Every map's monsters by level: shape a curve for HP, attack, defence and ratings, see each monster's numbers "
                "and what it does to a character.",
    needs_character=False,
)

INT_MAX = CM.INT_MAX
STAT_COLS = ["physical_attack", "magic_attack", "physical_defense", "magic_defense", "hit", "dodge", "critical", "critical_resistance"]
MEDUSA_MAPS = {204: (1,), 200: (2, 3)}
MEDUSA_NAMES = {204: "Medusa Island (Normal)", 200: "Medusa Island (Enhanced / Mythic)"}   # the game's own names
DIFFICULTY = {1: "Normal", 2: "Enhanced", 3: "Mythic"}
HERE = common.HERE
DATA = os.path.join(HERE, "data")
MEDUSA_STOCK = os.path.join(DATA, "medusa-stock-hp.json")
WONDERLAND = os.path.join(DATA, "wonderland-roster.json")
ATLANTIS = os.path.join(DATA, "atlantis-roster.json")
MEDUSA_ROSTER = os.path.join(DATA, "medusa-roster.json")
SWITCHES = {"w23": "monster.attack_w23_new_maps", "w25b": "monster.attack_w25_world_bosses"}
SUGGESTED = "monster.attack_suggested_low_level"
STAT_WORDS = {"hp": "HP", "attack": "attack", "defence": "defence", "ratings": "hit, dodge and crit"}
STEP_TEXT = {"w23": "attack raised by the 23 Nov monster-damage change (it can be switched off on Server rates)",
             "w25b": "world-boss attack raised by the 25 Nov change (it can be switched off on Server rates)"}
# who made other explicit monster values, in plain words (updated_by of gm_monster_attributes / gm_monster_spawn_edits)
WRITER_TEXT = [("mr3-parnitha-port", "the 25 Nov Parnitha Port rebuild to the original game's levels"), ("north-worldboss", "the north maps' scaling of 5 Nov (world boss)"), ("north-scale", "the north maps' scaling of 5 Nov"),
               ("thebes-selket", "the Thebes Selket change of 5 Nov"), ("b21-s1", "an HP change of 21 Nov"), ("b22-w11", "an HP change of 22 Nov"),
               ("b22-g2", "the Aether Sanctum change of 22 Nov"), ("gwadmin", "a GM monsters edit"), ("web:", "a GM monsters edit")]


def writer_text(by):
    for prefix, text in WRITER_TEXT:
        if (by or "").startswith(prefix):
            return text
    return "an earlier edit on GM monsters" if by else "an earlier edit"

PRESETS = [
    {"key": "north3x", "generated": True, "title": "North maps 3x at Lv200",
     # made up for the owner's request (triage B9); not from IGG or the wiki. Map set: SCALE-PROPOSAL-V2
     "why": "Our own curve, not from the original game: 100% at level 140 rising in a straight line to 300% at 200 for HP, "
            "attack and defence. Maps: Mycenae, Olympia, Larissa, Delphi Forest, Olympus, Elasson. On these maps every monster "
            "type already has its own attack and defence (north scale), so only HP moves.",
     "maps": [6, 7, 10, 20, 21, 22],
     "curves": {"all": {"hp": [[140, 100], [200, 300]], "attack": [[140, 100], [200, 300]], "defence": [[140, 100], [200, 300]]}}},
]


def _json(path, default=None):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def kind_of(mid):
    mid = int(mid)
    return "atlantis" if mid == 205 else "wonderland" if mid == 207 else "medusa" if mid in MEDUSA_MAPS else "spawns"


KINDS = {
    "spawns": {"groups": ["all", "normal", "elite", "boss"], "stats": list(CM.STATS)},
    "atlantis": {"groups": ["all", "normal", "elite", "boss"], "stats": ["hp", "attack"]},
    "wonderland": {"groups": ["all"] + list(CM.ISLANDS), "stats": ["hp", "attack"]},
    "medusa": {"groups": ["all", "normal", "elite", "boss"], "stats": ["hp", "attack"]},
}
KIND_TEXT = {
    "spawns": "HP changes at each monster's next respawn; attack, defence, hit, dodge and crit at its next hit.",
    "atlantis": "Atlantis monsters are made when a party enters: their level is the party's highest level and their HP grows "
                "with the party. The curve multiplies that. HP applies to runs that start afterwards; an attack curve multiplies "
                "the damage of every hit and applies at once. Their attack, defence and ratings come from the game's level "
                "formula, and only the damage can be curved here.",
    "wonderland": "Wonderland's monsters are set in the server code per island. A curve per island multiplies their HP (runs that "
                  "start afterwards) and the damage of every hit (at once). Their defence and ratings cannot be curved here.",
    "medusa": "Medusa Island: an attack curve multiplies the damage of every hit (at once). HP is saved as each monster's normal HP times the curve "
              "and applies after a server restart. Defence and ratings are fixed in the server code here.",
}


# ---------------------------------------------------------------------------------------------------------------- curves
def _curve_rows(ctx, mid):
    rows = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('grp', grp, 'stat', stat, 'points', points, 'note', note, "
                     "'by', updated_by, 'at', updated_at) ORDER BY grp, stat), '[]') FROM public.monster_curves WHERE map_id = %d)" % int(mid))
    return rows or []


def _curve_dict(rows):
    return {(r["grp"], r["stat"]): CM.clean_points(r["points"]) for r in rows}


def _curves_json(rows):
    out = {}
    for r in rows:
        out.setdefault(r["grp"], {})[r["stat"]] = [[int(a), float(b)] for a, b in r["points"]]
    return out


def _parts(mid):
    parts = [("monster_curves", "map_id = %d" % int(mid), "grp, stat")]
    if int(mid) in MEDUSA_MAPS:
        parts.append(("medusa_monster_rules", "difficulty = ANY(ARRAY[%s]::smallint[])" % ",".join(map(str, MEDUSA_MAPS[int(mid)])),
                      "difficulty, template_alias"))
    return parts


def _name(ctx, key):
    try:
        return ctx.catalog.name("monster", key) or None
    except Exception:          # noqa: BLE001 - a template the client catalogue lacks
        return None


def _u32(b, off):
    return struct.unpack_from("<I", b, off)[0] if len(b) >= off + 4 else None


def _rates(ctx, keys):
    rows = W._q(ctx, "(SELECT coalesce(json_object_agg(rate_key, value), '{}') FROM public.server_rates WHERE rate_key = ANY(ARRAY[%s]))"
                % ",".join(lit(k) for k in keys)) or {}
    return {k: float(v) for k, v in rows.items()}


def _maybe(ctx, sql, default):
    try:
        v = W._q(ctx, sql)
        return default if v is None else v
    except Exception:          # noqa: BLE001 - a table an older database lacks (W25 step tables)
        return default


# ---------------------------------------------------------------------------------------------------- spawn-row maps
def load_spawns(ctx, mid):
    """Every spawn of a spawn-row map with what the server uses (MonsterOverridePolicy + MonsterCombatProfileCatalog):
    level, packet HP, rank, the resolved profile before the curve, and which fields an explicit value fixes (and whose)."""
    d = W._q(ctx, """json_build_object(
      'published', (SELECT coalesce(json_agg(json_build_object('object', d.object_id, 'template', d.template_key, 'name', d.display_name,
           'head', encode(substring(d.clear_bytes from 1 for 32), 'hex'))), '[]') FROM monster_spawn_definitions d
           JOIN monster_content_publication p ON p.family = 'monsters' AND p.revision = d.revision WHERE d.map_id = %(m)d),
      'gm', (SELECT coalesce(json_agg(json_build_object('id', g.id, 'object', g.object_id, 'template', g.template_key, 'name', g.display_name,
           'note', g.note, 'by', g.updated_by, 'head', encode(substring(g.clear_bytes from 1 for 32), 'hex'))), '[]')
           FROM gm_monster_spawns g WHERE g.map_id = %(m)d AND g.enabled),
      'edits', (SELECT coalesce(json_agg(to_jsonb(e)), '[]') FROM gm_monster_spawn_edits e WHERE e.map_id = %(m)d),
      'attributes', (SELECT coalesce(json_agg(to_jsonb(t)), '[]') FROM gm_monster_attributes t WHERE t.map_id = %(m)d),
      'ranks', (SELECT coalesce(json_agg(json_build_object('template', g.template_key, 'map', g.source_map_id, 'elite', g.is_elite,
           'boss', g.is_boss, 'pet', g.is_pet, 'attack_type', g.attack_type)), '[]')
           FROM gameplay_monster_templates g JOIN gameplay_content_publication p ON p.revision = g.revision),
      'tuned', (SELECT coalesce(json_object_agg(template_key, critical_resistance), '{}') FROM monster_combat_balance WHERE map_id = %(m)d)
    )""" % {"m": int(mid)})
    b23 = _maybe(ctx, "(SELECT coalesce(json_object_agg(template_key, json_build_array(physical_attack, magic_attack)), '{}') "
                      "FROM public.w23_monster_attack_backup WHERE map_id = %d)" % int(mid), {})
    b25 = _maybe(ctx, "(SELECT coalesce(json_object_agg(template_key, json_build_array(physical_attack, magic_attack)), '{}') "
                      "FROM public.w25_world_boss_attack_backup WHERE map_id = %d)" % int(mid), {})
    sug = _maybe(ctx, "(SELECT coalesce(json_object_agg(template_key, physical_attack), '{}') FROM public.w25_suggested_attack "
                      "WHERE map_id = %d)" % int(mid), {})
    rates = _rates(ctx, list(SWITCHES.values()) + [SUGGESTED])
    on = {step: rates.get(key, 1.0) >= 1 for step, key in SWITCHES.items()}
    sug_on = rates.get(SUGGESTED, 0.0) >= 1
    exact, fallback = {}, {}
    for r in d["ranks"]:
        if r["map"] is not None:
            exact[(int(r["map"]), r["template"])] = r
        fallback.setdefault(r["template"], r)
    edits = {int(e["object_id"]): e for e in d["edits"]}
    attrs = {}
    for a in d["attributes"]:
        note, by = a.get("note") or "", a.get("updated_by") or ""
        step = "w23" if by == "w23-monster-damage" or "[W23 attack]" in note else \
               "w25b" if by == "w25-world-boss" or "[W25 attack]" in note else None
        attrs[a["template_key"]] = dict(a, _step=step, _off=(b23 if step == "w23" else b25).get(a["template_key"]) if step else None)
    tuned = {k: int(v) for k, v in (d.get("tuned") or {}).items()}

    def owner_of(row, step=None):
        by = (row or {}).get("updated_by") or ""
        if step:
            return {"kind": "step", "text": STEP_TEXT[step], "by": by}
        if by.startswith("hand:"):
            return {"kind": "hand", "text": "hand edit" + ("" if by[5:] in ("", "editor") else " by " + by[5:]), "by": by}
        return {"kind": "generated", "text": "set by " + writer_text(by), "by": by}

    spawns = []
    for src in ("published", "gm"):
        for s in d[src]:
            b = bytes.fromhex(s["head"])
            obj = int(s["object"])
            e = edits.get(obj) if src == "published" else None
            # a GM spawn's level and HP are in its own packet; a spawn-edit row still adds its attack / defence / ratings
            # (the server's per-spawn attribute layer, e.g. MR3's Parnitha Port attack)
            ge = edits.get(obj) if src == "gm" else None
            if e and e.get("enabled") is False:
                continue
            packet_level, packet_hp = _u32(b, 12) or 1, _u32(b, 24) or 0
            level = int(e["level"]) if e and e.get("level") is not None else packet_level
            hp_explicit = bool(e and e.get("maximum_health") is not None)
            hp = int(e["maximum_health"]) if hp_explicit else packet_hp
            rk = exact.get((int(mid), s["template"])) or fallback.get(s["template"])
            elite, boss, pet = bool(rk and rk.get("elite")), bool(rk and rk.get("boss")), bool(rk and rk.get("pet"))
            prof = CM.formula(level, elite, boss)
            if s["template"] in tuned:
                prof["critical_resistance"] = tuned[s["template"]]
            if s["template"] in CM.PASSIVE:
                prof["physical_attack"] = prof["magic_attack"] = 1
            prof["level"] = level
            explicit = {}
            a = attrs.get(s["template"])
            if a:
                vals = {c: a.get(c) for c in STAT_COLS}
                if a["_step"] and not on[a["_step"]]:
                    off = a["_off"] or [None, None]
                    vals["physical_attack"], vals["magic_attack"] = off[0], off[1]
                for c, v in vals.items():
                    if v is not None:
                        prof[c] = int(v)
                        explicit[c] = owner_of(a, a["_step"] if c in ("physical_attack", "magic_attack") and a["_step"] and on[a["_step"]] else None)
                if a.get("level") is not None:
                    prof["level"] = int(a["level"])
            for row in (e, ge):
                if not row:
                    continue
                for c in STAT_COLS:
                    if row.get(c) is not None:
                        prof[c] = int(row[c])
                        explicit[c] = owner_of(row)
            if s["template"] in tuned and "critical_resistance" not in explicit:
                explicit["critical_resistance"] = {"kind": "tuned", "text": "crit resistance tuning (monster combat balance)", "by": ""}
            suggested = False
            spawn_attack = any(r and r.get("physical_attack") is not None for r in (e, ge))     # a per-spawn attack is final (MR3)
            if sug_on and s["template"] in sug and prof["physical_attack"] < int(sug[s["template"]]) and not spawn_attack:
                prof["physical_attack"] = int(sug[s["template"]])
                explicit["physical_attack"] = {"kind": "suggested", "text": "physical attack raised for Lv30-109 normal monsters by the Server rates switch \"Suggested: low-level physical normals hurt\" (the curve does not change it)", "by": ""}
                suggested = True
            spawns.append({"source": src, "object": obj, "template": s["template"],
                           "name": _name(ctx, s["template"]) or s.get("name") or s["template"],
                           "level": level, "hp": hp, "hp_explicit": hp_explicit,
                           "hp_owner": owner_of(e) if hp_explicit else None,
                           "elite": elite, "boss": boss, "pet": pet, "passive": s["template"] in CM.PASSIVE,
                           "magic": bool(rk and rk.get("attack_type") == 2), "profile": prof, "explicit": explicit,
                           "suggested": suggested})
    return spawns


def effective_spawn(mid, s, curves):
    """The server's values for one spawn under `curves` ({(group, stat): points})."""
    prof = CM.curved_profile(mid, s["template"], s["profile"], set(s["explicit"]), curves, s["elite"], s["boss"], s["pet"],
                             suggested=s.get("suggested", False))
    hp = CM.spawn_health(mid, s["hp"], s["level"], s["elite"], s["boss"], s["pet"], s["hp_explicit"], curves)
    return hp, prof


def _dots_spawns(mid, spawns, curves):
    """One dot per (monster type, level, HP, fixed values): count, base values (before any curve) and today's values."""
    dots = {}
    for s in spawns:
        k = (s["template"], s["level"], s["hp"], json.dumps(s["explicit"], sort_keys=True), json.dumps(s["profile"], sort_keys=True))
        if k in dots:
            dots[k]["count"] += 1
            dots[k]["objects"].append(s["object"])
            continue
        hp_now, prof_now = effective_spawn(mid, s, curves)
        dots[k] = {"template": s["template"], "name": s["name"], "level": s["level"], "count": 1,
                   "rank": "boss" if s["boss"] else "elite" if s["elite"] else "normal", "pet": s["pet"], "passive": s["passive"],
                   "magic": s["magic"], "base": dict(s["profile"], hp=s["hp"]), "now": dict(prof_now, hp=hp_now),
                   "fixed": dict(s["explicit"], **({"hp": s["hp_owner"]} if s["hp_explicit"] else {})),
                   "suggested": s["suggested"], "objects": [s["object"]], "gm_spawn": s["source"] == "gm"}
    return sorted(dots.values(), key=lambda x: (x["level"], x["name"]))


# ---------------------------------------------------------------------------------------------------- code-built maps
def _dots_atlantis(ctx, curves, party_level, party_size):
    roster = (_json(ATLANTIS, {}) or {}).get("roster") or []
    base_hp = (_json(ATLANTIS, {}) or {}).get("rank_base_hp") or {"normal": 15000, "elite": 75000, "boss": 500000}
    rates = _rates(ctx, ["instance.atlantis_%s_%s_percent" % (r, k) for r in CM.RANKS for k in ("hp", "damage")])
    dots = []
    for r in roster:
        rank, stage = r["rank"], int(r["stage"])
        hp_stock = CM.atlantis_hp(int(base_hp[rank]), party_level, party_size, stage)
        slider_hp = rates.get("instance.atlantis_%s_hp_percent" % rank, 100.0)
        hp_base = CM.scale(hp_stock, slider_hp, CM.UINT_MAX)
        hp_now = CM.scale(hp_base, CM.percent(curves, rank, "hp", party_level), CM.UINT_MAX)
        prof = CM.formula(party_level, rank == "elite", rank == "boss")
        dmg_slider = rates.get("instance.atlantis_%s_damage_percent" % rank, 100.0)
        dmg_now = float(CM.percent(curves, rank, "attack", party_level)) * dmg_slider / 100
        dots.append({"template": r["template"], "name": _name(ctx, r["template"]) or r["name"], "level": party_level,
                     "count": int(r["count"]), "rank": rank, "stage": stage, "pet": False, "passive": False, "magic": False,
                     "base": dict(prof, level=party_level, hp=hp_base, damage_pct=dmg_slider),
                     "now": dict(prof, level=party_level, hp=hp_now, damage_pct=round(dmg_now, 4)), "fixed": {},
                     "note": "stage %d, a party of %d with highest level %d%s" % (stage, party_size, party_level,
                             "; slider HP %g%%" % slider_hp if slider_hp != 100 else "")})
    return dots


def _dots_wonderland(ctx, curves, camp):
    W8 = _json(WONDERLAND, {}) or {}
    rows = (W8.get("roster") or {}).get(camp) or []
    rates = _rates(ctx, ["instance.wonderland_island%d_%s_percent" % (i, k) for i in range(1, 9) for k in ("hp", "damage")])
    dots, seen = [], {}
    for r in rows:
        if r.get("allied") or r.get("role") == "FiringHoop":
            continue
        isl = int(r["island"])
        key = (r["key"], isl, r["hp"], r["level"])
        if key in seen:
            seen[key]["count"] += 1
            continue
        level = int(r["level"])
        slider_hp = rates.get("instance.wonderland_island%d_hp_percent" % isl, 100.0)
        hp_base = CM.scale(int(r["hp"]), slider_hp, CM.UINT_MAX)
        hp_now = CM.scale(hp_base, CM.percent(curves, "island%d" % isl, "hp", level), CM.UINT_MAX)
        dmg_slider = rates.get("instance.wonderland_island%d_damage_percent" % isl, 100.0)
        dmg_now = float(CM.percent(curves, "island%d" % isl, "attack", level)) * dmg_slider / 100
        prof = {"level": level, "physical_attack": int(r.get("pa") or 0), "magic_attack": int(r.get("ma") or 0),
                "physical_defense": int(r.get("pd") or 0), "magic_defense": int(r.get("md") or 0), "hit": int(r.get("hit") or 0),
                "dodge": int(r.get("dodge") or 0), "critical": int(r.get("crit") or 0), "critical_resistance": 0}
        d = {"template": r["key"], "name": r.get("name") or _name(ctx, r["key"]) or r["key"], "level": level, "count": 1,
             "rank": "boss" if r.get("boss") else "normal", "island": isl, "group": "island%d" % isl, "pet": False,
             "passive": False, "magic": bool(r.get("magic")),
             "base": dict(prof, hp=hp_base, damage_pct=dmg_slider), "now": dict(prof, hp=hp_now, damage_pct=round(dmg_now, 4)),
             "fixed": {}, "note": "island %d%s" % (isl, "; slider HP %g%%, damage %g%%" % (slider_hp, dmg_slider)
                                                    if slider_hp != 100 or dmg_slider != 100 else "")}
        seen[key] = d
        dots.append(d)
    return dots


def _medusa_stock():
    d = _json(MEDUSA_STOCK, {}) or {}
    try:
        return {k: int(v) for k, v in d["normal_hp"].items()}, {int(k): int(v) for k, v in d["difficulty_multiplier"].items()}
    except (KeyError, ValueError, TypeError):
        return {}, {}


def _medusa_names():
    return {r["alias"]: r for r in (_json(MEDUSA_ROSTER, {}) or {}).get("roster") or []}


def _dots_medusa(ctx, mid, curves, difficulty):
    rules = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('alias', template_alias, 'level', monster_level, 'hp', maximum_health) "
                      "ORDER BY template_alias), '[]') FROM medusa_monster_rules WHERE enabled AND difficulty = %d)" % int(difficulty)) or []
    stock, mult = _medusa_stock()
    names = _medusa_names()
    dots = []
    for r in rules:
        alias, level = r["alias"], int(r["level"])
        info = names.get(alias) or {}
        rank = info.get("rank") or ("boss" if alias.startswith("boss-") else "elite" if alias.startswith("elite-") else "normal")
        key = info.get("normal_template") if int(difficulty) == 1 else info.get("enhanced_template")
        stock_hp = stock[alias] * mult[int(difficulty)] if alias in stock and int(difficulty) in mult else int(r["hp"])
        hp_curve = CM.scale(stock_hp, CM.percent(curves, rank, "hp", level), CM.UINT_MAX)
        dmg = float(CM.percent(curves, rank, "attack", level))
        dots.append({"template": key or alias, "alias": alias, "name": info.get("name") or (key and _name(ctx, key)) or alias,
                     "level": level, "count": 1, "rank": rank, "pet": False, "passive": False, "magic": False,
                     "base": {"level": level, "hp": stock_hp, "damage_pct": 100.0},
                     "now": {"level": level, "hp": int(r["hp"]), "hp_curve": hp_curve, "damage_pct": dmg},
                     "fixed": {}, "difficulty": int(difficulty),
                     "note": "%s; HP now %s (stock %s)" % (DIFFICULTY.get(int(difficulty)), "{:,}".format(int(r["hp"])), "{:,}".format(stock_hp))})
    return dots


# ---------------------------------------------------------------------------------------------------------------- routes
@M.get("maps")
def maps(ctx):
    lv = "(get_byte(%(c)s, 12) + get_byte(%(c)s, 13) * 256 + get_byte(%(c)s, 14) * 65536)"
    rows = W._q(ctx, """(SELECT coalesce(json_agg(r ORDER BY r.map_id), '[]') FROM (SELECT m.map_id, m.scene_key AS scene,
        (SELECT count(*) FROM monster_spawn_definitions d JOIN monster_content_publication p ON p.family = 'monsters' AND p.revision = d.revision
          WHERE d.map_id = m.map_id) AS published,
        (SELECT count(*) FROM gm_monster_spawns g WHERE g.map_id = m.map_id AND g.enabled) AS gm,
        (SELECT count(*) FROM public.monster_curves c WHERE c.map_id = m.map_id) AS curves,
        (SELECT json_build_array(min(x.l), max(x.l), percentile_disc(0.5) WITHIN GROUP (ORDER BY x.l)) FROM (
          SELECT %(d)s AS l FROM monster_spawn_definitions d JOIN monster_content_publication p ON p.family = 'monsters'
            AND p.revision = d.revision WHERE d.map_id = m.map_id AND length(d.clear_bytes) >= 16
          UNION ALL SELECT %(g)s FROM gm_monster_spawns g WHERE g.map_id = m.map_id AND g.enabled AND length(g.clear_bytes) >= 16) x) AS levels
        FROM map_templates m) r
        WHERE r.published + r.gm > 0 OR r.map_id IN (200, 204, 205, 207))""" % {
        "d": lv % {"c": "d.clear_bytes"}, "g": lv % {"c": "g.clear_bytes"}})
    medusa_levels = W._q(ctx, "(SELECT coalesce(json_object_agg(difficulty, json_build_array(lo, hi, n)), '{}') FROM (SELECT difficulty, "
                              "min(monster_level) lo, max(monster_level) hi, count(*) n FROM medusa_monster_rules WHERE enabled GROUP BY difficulty) x)") or {}
    for r in rows:
        mid = int(r["map_id"])
        r["name"] = MEDUSA_NAMES.get(mid) or SEC.section_name(mid) or W._map_name(ctx, mid)
        decorate(r)
        r["kind"] = kind_of(mid)
        r["groups"], r["stats"] = KINDS[r["kind"]]["groups"], KINDS[r["kind"]]["stats"]
        r["why"] = KIND_TEXT[r["kind"]]
        r["spawns"] = int(r.get("published") or 0) + int(r.get("gm") or 0)
        if r["kind"] == "atlantis":
            r["spawns"], r["levels"] = sum(int(x["count"]) for x in (_json(ATLANTIS, {}) or {}).get("roster") or []), [90, 200, 150]
        elif r["kind"] == "wonderland":
            rows8 = ((_json(WONDERLAND, {}) or {}).get("roster") or {}).get("athens") or []
            lv8 = [int(x["level"]) for x in rows8 if not x.get("allied")]
            r["spawns"], r["levels"] = len(lv8), ([min(lv8), max(lv8), sorted(lv8)[len(lv8) // 2]] if lv8 else None)
        elif r["kind"] == "medusa":
            ds = [medusa_levels.get(str(dd)) for dd in MEDUSA_MAPS[mid] if medusa_levels.get(str(dd))]
            r["spawns"] = sum(x[2] for x in ds)
            r["levels"] = [min(x[0] for x in ds), max(x[1] for x in ds), ds[0][0]] if ds else None
            r["difficulties"] = [{"id": dd, "name": DIFFICULTY[dd]} for dd in MEDUSA_MAPS[mid]]
    sections = SEC.grouped([dict(r, id=r["map_id"]) for r in rows])
    for g in sections:                     # regular maps in game order (median spawn level), towns first
        g["maps"].sort(key=lambda m: (not m.get("town"), (m.get("levels") or [0, 0, SEC.TYPICAL_LEVEL.get(m["map_id"], 0)])[2] or 0,
                                      m["map_id"]))
    return {"maps": rows, "presets": PRESETS, "sections": sections, "kinds": KINDS,
            "bounds": {"min_pct": 10, "max_pct": 500, "max_points": CM.MAX_POINTS, "min_level": 1, "max_level": 200}}


MINIMAPS = os.path.join(HERE, "static", "modules", "character-minimaps")


def decorate(r):
    """Section and a picture for the map picker: the client minimap (static/modules/character-minimaps/<scene>.png)."""
    info = SEC.map_info(r["map_id"])
    r.update(section=info["section"], section_title=info["section_title"], town=info["town"])
    scene = (r.get("scene") or "").lower()
    r["thumb"] = ("/static/modules/character-minimaps/%s.png" % scene) if scene and os.path.exists(os.path.join(MINIMAPS, scene + ".png")) else None
    lv = r.get("levels")
    if not (isinstance(lv, list) and len(lv) == 3 and lv[0] is not None):
        r["levels"] = None
    return r


def _opts(b):
    party_level = W._int(b.get("party_level", 150), 90, 200, "party level")
    party_size = W._int(b.get("party_size", 5), 1, 5, "party size")
    camp = b.get("camp") if b.get("camp") in ("athens", "sparta") else "athens"
    return party_level, party_size, camp


def dots_for(ctx, mid, curves, b):
    kind = kind_of(mid)
    party_level, party_size, camp = _opts(b)
    if kind == "atlantis":
        return _dots_atlantis(ctx, curves, party_level, party_size)
    if kind == "wonderland":
        return _dots_wonderland(ctx, curves, camp)
    if kind == "medusa":
        dif = int(b.get("difficulty") or MEDUSA_MAPS[int(mid)][0])
        if dif not in MEDUSA_MAPS[int(mid)]:
            raise Bad("map %d holds Medusa difficulty %s" % (mid, " and ".join(DIFFICULTY[x] for x in MEDUSA_MAPS[int(mid)])))
        return _dots_medusa(ctx, mid, curves, dif)
    return _dots_spawns(mid, load_spawns(ctx, mid), curves)


@M.post("load")
def load_route(ctx):
    """POST {map, party_level?, party_size?, camp?, difficulty?} - the map's monsters (one dot per type and level) and its curves."""
    b = ctx.body or {}
    mid = W._int(b.get("map"), 0, 255, "map")
    rows = _curve_rows(ctx, mid)
    curves = _curve_dict(rows)
    kind = kind_of(mid)
    dots = dots_for(ctx, mid, curves, b)
    if kind != "spawns":
        dots = TP.apply_to_dots(ctx, mid, dots)      # E4: per-monster hand-edit percents after the curve
    return {"map": mid, "name": MEDUSA_NAMES.get(mid) or SEC.section_name(mid) or W._map_name(ctx, mid), "kind": kind, "why": KIND_TEXT[kind],
            "groups": KINDS[kind]["groups"], "stats": KINDS[kind]["stats"], "curves": _curves_json(rows),
            "curve_rows": [dict(r, points=[[int(a), float(c)] for a, c in r["points"]]) for r in rows],
            "dots": dots, "version": W._version(ctx, _parts(mid)),
            "fixed_types": sorted({d["name"] for d in dots if d.get("fixed")}),
            "applies": KIND_TEXT[kind]}


def _clean_curves(mid, raw):
    """{group: {stat: points}} -> {(group, stat): clean points}; refuses a group or stat the map has no use for."""
    kind = kind_of(mid)
    if not isinstance(raw, dict):
        raise Bad("curves must be {group: {stat: [[level, percent], ...]}}")
    out = {}
    for g, stats in raw.items():
        if g not in KINDS[kind]["groups"]:
            raise Bad("%s has no '%s' group (it has %s)" % (SEC.section_name(mid) or "map %d" % mid, g, ", ".join(KINDS[kind]["groups"])))
        if not isinstance(stats, dict):
            raise Bad("curves.%s must be {stat: points}" % g)
        for st, pts in stats.items():
            if pts is None:
                continue
            if st not in KINDS[kind]["stats"]:
                raise Bad("%s is fixed in the server code on %s." % (STAT_WORDS.get(st, st).capitalize(), SEC.section_name(mid) or "map %d" % mid))
            try:
                out[(g, st)] = CM.clean_points(pts)
            except CM.CurveError as e:
                raise Bad("%s %s curve: %s" % (g, st, e))
    return out


@M.post("preview")
def preview(ctx):
    """POST {map, curves, ...} - every dot today and with these curves (the server's maths), plus what would change."""
    b = ctx.body or {}
    mid = W._int(b.get("map"), 0, 255, "map")
    new = _clean_curves(mid, b.get("curves"))
    old_rows = _curve_rows(ctx, mid)
    now_dots = dots_for(ctx, mid, _curve_dict(old_rows), b)
    new_dots = dots_for(ctx, mid, new, b)
    changed = []
    for a, z in zip(now_dots, new_dots):
        diff = {k: [a["now"].get(k), z["now"].get(k)] for k in z["now"] if a["now"].get(k) != z["now"].get(k) and k != "level"}
        if kind_of(mid) == "medusa" and a["now"].get("hp") != z["now"].get("hp_curve"):
            diff["hp"] = [a["now"].get("hp"), z["now"].get("hp_curve")]
        if diff:
            changed.append({"name": a["name"], "template": a["template"], "level": a["level"], "count": a["count"], "diff": diff})
    rows_now = {(r["grp"], r["stat"]) for r in old_rows}
    return {"dots": new_dots, "changed": changed[:400], "changed_count": len(changed),
            "curves_added": sorted("%s/%s" % k for k in set(new) - rows_now),
            "curves_removed": sorted("%s/%s" % k for k in rows_now - set(new))}


@M.post("save")
def save(ctx):
    """POST {map, curves: {group: {stat: points}}, version, note, difficulty?} - the map's curves replace what is stored.
    monster_curves rows (hot: the game server reloads them); on Medusa also the rules' HP (stock x the HP curve)."""
    b = ctx.body or {}
    mid = W._int(b.get("map"), 0, 255, "map")
    new = _clean_curves(mid, b.get("curves"))
    note = str(b.get("note") or "")[:200]
    actor = getattr(common.ACTOR, "name", None) or "editor"
    stmts = [W._ver_guard(_parts(mid), b.get("version"), "the curves of this map"),
             "DELETE FROM public.monster_curves WHERE map_id = %d" % mid]
    for (g, st), pts in sorted(new.items()):
        stmts.append("INSERT INTO public.monster_curves (map_id, grp, stat, points, note, updated_by) VALUES (%d, %s, %s, %s::jsonb, %s, %s)"
                     % (mid, lit(g), lit(st), lit(json.dumps(CM.to_json_points(pts))), lit(note or "monster stats & curve"),
                        lit(("curve:" + str(actor))[:64])))
    scopes = [common.scope("monster_curves", "map_id = %d" % mid)]
    fields = ["monster_curves.*"]
    applies = "hot_reload"
    medusa_rows = 0
    if kind_of(mid) == "medusa":
        stock, mult = _medusa_stock()
        names = _medusa_names()
        for dif in MEDUSA_MAPS[mid]:
            rules = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('alias', template_alias, 'level', monster_level, 'hp', "
                              "maximum_health)), '[]') FROM medusa_monster_rules WHERE enabled AND difficulty = %d)" % dif) or []
            for r in rules:
                alias = r["alias"]
                if alias not in stock or dif not in mult:
                    continue
                rank = (names.get(alias) or {}).get("rank") or ("boss" if alias.startswith("boss-") else "elite" if alias.startswith("elite-") else "normal")
                hp = CM.scale(stock[alias] * mult[dif], CM.percent(new, rank, "hp", int(r["level"])), CM.UINT_MAX)
                if hp != int(r["hp"]):
                    medusa_rows += 1
                    stmts.append("UPDATE medusa_monster_rules SET maximum_health = %d, updated_at = now() WHERE difficulty = %d AND "
                                 "template_alias = %s" % (hp, dif, lit(alias)))
        if medusa_rows:
            scopes.append(common.scope("medusa_monster_rules", "difficulty = ANY(ARRAY[%s]::smallint[])" % ",".join(map(str, MEDUSA_MAPS[mid]))))
            fields.append("medusa_monster_rules.maximum_health")
            applies = "after_restart"
    name = SEC.section_name(mid) or W._map_name(ctx, mid)
    act = "monster curves of %s: %d curve(s)%s" % (name, len(new), ", %d Medusa HP value(s)" % medusa_rows if medusa_rows else "")
    r = W._write(ctx, scopes, act, stmts, fields, guard=["medusa"] if medusa_rows else (), applies=applies, target="monster curves")
    # Hot reload: the game server picks the curves up now (its 10 s poll does it anyway if this call fails).
    ch = r.get("change") or {}
    r["reload"] = STG._monster_reload(ctx.app, {"tables": ["monster_curves"], "id": ch.get("id") or "curves",
                                                 "change_id": ch.get("id"), "action": act, "actor": str(actor)})
    if "after the next restart" in r["reload"] and "refused" not in r["reload"]:
        r["reload"] += " (the game server also checks for new curves every 10 seconds)"
    r["medusa_rows"] = medusa_rows
    return r


@M.post("apply")
def apply_retired(ctx):
    raise Bad("This page no longer writes curves into monster rows: the game server applies the curves itself now. "
              "Reload the page and save the curve again.")


@M.post("sliders_save")
def sliders_retired(ctx):
    raise Bad("The Atlantis and Wonderland sliders became curves on this page. Reload the page.")


# ---- Hand edits (MONSTERS-SPEC section 6, step E3): marked spawn-edit rows that win over the curve (modules/_hand_edits.py)
def _hand_map(b):
    return W._int(b.get("map"), 0, 255, "map")


@M.post("hand_load")
def hand_load(ctx):
    """POST {map, objects} -> {version, hand: [rows], blocked: reason or null, attack_locked: reason or null}."""
    b = ctx.body or {}
    mid = _hand_map(b)
    if kind_of(mid) != "spawns":        # E4: a percent per monster template
        t = str(b.get("template") or "")
        have = TP.rows(ctx, mid)
        return {"version": TP.version(ctx, mid, t) if TP.available(ctx) else None, "available": TP.available(ctx),
                "percent": {s: have.get((t, s)) for s in TP.STATS}, "kind": kind_of(mid)}
    objects = HE._objects(b.get("objects"))
    spawns = load_spawns(ctx, mid)
    blocked = locked = None
    hand = []
    try:
        hand = HE.check(ctx, mid, objects, spawns, {})
    except Bad as e:
        blocked = str(e).replace("cannot hand-edit: ", "")
    if not blocked:
        try:
            HE.check(ctx, mid, objects, spawns, {"physical_attack": 1})
        except Bad as e:
            locked = str(e).replace("cannot hand-edit: ", "")
    gm = sorted({s["name"] for s in spawns if int(s["object"]) in set(objects) and s["source"] == "gm"})
    return {"version": HE.version(ctx, mid, objects), "hand": hand, "blocked": blocked, "attack_locked": locked,
            "hp_locked": ("added on GM monsters, so their base HP is set there (the curve still scales it)" if gm else None)}


@M.post("hand_save")
def hand_save(ctx):
    """POST {map, objects, values: {hp, physical_attack, ...} (null = follow the curve) | reset: true, version}."""
    b = ctx.body or {}
    mid = _hand_map(b)
    actor = getattr(common.ACTOR, "name", None) or "editor"
    if kind_of(mid) != "spawns":
        return TP.save(ctx, mid, kind_of(mid), b.get("template"), b, actor)
    return HE.save(ctx, mid, load_spawns(ctx, mid), b, actor)


# ---- Test character (MONSTERS-SPEC step 4): its numbers come from the game server (modules/_test_build.py) ------------
@M.get("build_options")
def build_options(ctx):
    return {"classes": TB.CLASS_NAMES, "presets": TB.PRESETS, "picks": TB.PICKS, "saved": TB.listing(ctx),
            "limits": {"level": [1, 200], "quality": [1, 20], "grade": [1, 25], "stats": [0, 5], "stones": [0, 4], "talent_rank": [0, 100],
                       "client_talent_cap": 60, "original_quality": 10, "original_grade": 12}}


@M.post("build")
def build(ctx):
    """POST {profession, level, quality, grade, stats, stones, stone_level, talent_rank, spread?} -> the server's numbers."""
    return TB.compute(ctx, ctx.body or {})


@M.post("build_save")
def build_save(ctx):
    b = ctx.body or {}
    return {"saved": TB.save(ctx, b.get("name"), b.get("build") or {})}


@M.post("build_delete")
def build_delete(ctx):
    return {"saved": TB.delete(ctx, (ctx.body or {}).get("name"))}


# ---- "Damage to a character" (static/shared/damage_calc.js) ----------------------------------------------------------
@M.get("calc")
def calc(ctx):
    """Characters for the damage calculator plus the code-defined Wonderland roster.

    Character values are an estimate from character_stat_summary (equipment, holy stones, talents ... as that view sums them;
    no buffs, pet merge or zodiac). Its damage_absorb adds InjureImbibe (both channels), PhysicalDamageAbsorb and
    MagicDamageAbsorb; the server keeps physical and magic absorb apart, so the typed equipment parts are split out here
    (PostgresCharacterCombatSecondaryProjectionSql). Read-only."""
    rows = W._q(ctx, """(SELECT coalesce(json_agg(r ORDER BY r.level DESC, r.name), '[]') FROM (
        SELECT s.user_id, s.name, s.profession, s.level, s.max_hp, s.physical_defense, s.magic_defense, s.dodge,
               s.critical_resistance, s.damage_absorb,
               coalesce((SELECT sum(CASE WHEN v.vals IS NULL THEN 0 ELSE coalesce(nullif(v.vals[least(greatest(ce.item_quality::int, 1),
                   array_length(v.vals, 1))], '')::numeric, 0) END) FILTER (WHERE k.key = 'PhysicalDamageAbsorb')
                 FROM character_equip ce JOIN official_item_template_content it ON it.id = ce.prop_id
                 CROSS JOIN (VALUES ('PhysicalDamageAbsorb'), ('MagicDamageAbsorb')) k(key)
                 LEFT JOIN LATERAL (SELECT string_to_array(it.stats->>k.key, ',') AS vals WHERE it.stats ? k.key) v ON true
                 WHERE ce.user_id = s.user_id), 0) AS phys_only,
               coalesce((SELECT sum(CASE WHEN v.vals IS NULL THEN 0 ELSE coalesce(nullif(v.vals[least(greatest(ce.item_quality::int, 1),
                   array_length(v.vals, 1))], '')::numeric, 0) END) FILTER (WHERE k.key = 'MagicDamageAbsorb')
                 FROM character_equip ce JOIN official_item_template_content it ON it.id = ce.prop_id
                 CROSS JOIN (VALUES ('PhysicalDamageAbsorb'), ('MagicDamageAbsorb')) k(key)
                 LEFT JOIN LATERAL (SELECT string_to_array(it.stats->>k.key, ',') AS vals WHERE it.stats ? k.key) v ON true
                 WHERE ce.user_id = s.user_id), 0) AS magic_only
        FROM character_stat_summary s WHERE s.level >= 1 ORDER BY s.level DESC LIMIT 400) r)""")
    chars = []
    for r in rows:
        ab, po, mo = int(r.get("damage_absorb") or 0), int(r.get("phys_only") or 0), int(r.get("magic_only") or 0)
        chars.append({"id": r["user_id"], "name": r["name"], "profession": r["profession"], "level": int(r["level"] or 1),
                      "hp": max(1, int(r["max_hp"] or 1)), "pd": int(r["physical_defense"] or 0), "md": int(r["magic_defense"] or 0),
                      "pabs": max(0, ab - mo), "mabs": max(0, ab - po), "dodge": int(r["dodge"] or 0),
                      "crit_res": int(r["critical_resistance"] or 0), "pred": 0, "mred": 0, "cred": 0,
                      "source": "Estimated from equipment and the stat summary: no buffs, pet merge or zodiac. Change any box to try other gear."})
    return {"characters": chars, "attack_interval": 23 / 12}
