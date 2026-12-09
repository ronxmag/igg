"""modules/drops.py - Loot & drops > Drop browser (editor overhaul, Phase 2). Browsing is read-only; the Scale chances
tab (scale/preview, scale/apply at the end of this file) changes stored loot-table chances.

Every way an item reaches a monster's corpse, in one place, both ways round: pick an item and see every monster that
drops it (map, level, rank, chance), or pick a monster and see everything it drops. The page computes the chances from
the rows sent here with the SAME rule as the game server (kept in one place: _chance_note below and drops.js chance()):

  * Loot tables (monster_loot_rules; a "template@map" table wins for that monster on that map). Per rule, per kill:
    threshold = stored basis points x the drop.chance rate (truncated, capped at 100%), except items listed in the
    unit's GODSWAR_LOOT_FLAT_CHANCE_ITEMS, which keep their stored chance (LootFlatChanceItems.ThresholdBasisPoints).
    Rules are rolled in table order and the roll stops at the table's drops per kill x drop.max_items
    (MonsterLootContentSnapshot.Roll), so a late rule on a full table drops less often than its chance says.
  * The map/tier gate (drop_tier_overrides, NpcContentOverrides.SkipsAllLoot): a kill first rolls "drops anything" at
    the row's chance for its map (or the all-maps row, map -1) and tier (_boss / _elite / normal from the key).
  * Event windows (event_drop_windows): the listed items drop from loot tables only while the window is open.
  * Medusa Island (medusa_monster_loot_rules): per difficulty, same chance rule (MedusaMonsterContentSnapshot).
  * Special drops rolled in code, outside the tables (SPECIALS below; each names its source file).
Rarity: a rule with a roll profile (loot_roll_profiles) rolls its attribute count and quality per kill; the weights are
sent so the page can show the odds of 2, 3 and 4 attributes.
"""
import json

from . import common, world as W, monsters as MON, _monster_sections as S

M = common.module(
    "drops", "Drop browser", icon={"sprite": 1063}, order=63, status="ready", needs_character=False, parent="loot",
    description="Every item monsters can drop and every monster that drops it, with the real chance per kill. "
                "Filter by map, monster rank, level and rarity; scale many chances at once. To edit one monster's drops: Monster loot.")

# Code-only drops (no loot rule): name, items, who drops it, the rates that set it. Kept in step with the server by
# tests/test_drops_unit.py, which reads these files from the repo.
SPECIALS = [
    {"key": "golden_gem", "name": "Golden Gem", "items": [4259], "who": "world_bosses_own_map",
     "chance_rate": "drop.golden_gem_chance_bp", "flat": True, "source": "GoldenGemLootRule.cs",
     "text": "Open-map world bosses, killed on their own map."},
    {"key": "god_gems", "name": "Olympian gems (one of four)", "items": [4910, 4911, 4912, 4913], "who": "world_bosses",
     "switch_rate": "gem.god_gem_drops", "chance_rate": "gem.god_gem_drop_chance_bp", "flat": True, "split": 4,
     "source": "GodGemLootRule.cs", "text": "Open-map world bosses; which of the four is random."},
    {"key": "skill_book_chests", "name": "Skill-book chest", "items": [6520, 6521, 6522, 6523], "who": "skill_book_chests",
     "switch_rate": "drop.skill_book_chests", "chance_rate": "drop.skill_book_chest_chance_bp", "flat": True,
     "source": "SkillBookChestLootRule.cs", "text": "Each open-map world boss drops its own tier's chest, on its own map."},
    {"key": "magic_bell", "name": "Magic Bell", "items": [4113], "who": "magic_bell",
     "switch_rate": "pet.magic_bell_drops", "chance_rate": "pet.magic_bell_drop_chance_bp", "flat": True,
     "source": "MagicBellLootRule.cs", "text": "15 named bosses and elites, on any map."},
    {"key": "valour_laurel", "name": "Valour Laurel", "items": [4900], "who": "level_140_170_elite_boss",
     "chance_rate": "medal.laurel_elite_chance_bp", "count_rate": "medal.laurel_boss_count", "flat": True,
     "source": "MedalLootRule.cs", "text": "Level 140-170 elites (chance) and bosses (always, several), faction guards excluded."},
    {"key": "aether_crest", "name": "Aether Crest", "items": [4901], "who": "aether_sanctum",
     "chance_rate": "medal.crest_normal_chance_bp", "count_rate": "medal.crest_boss_count", "flat": True,
     "source": "MedalLootRule.cs", "text": "Aether Sanctum: normals (chance) and bosses (always, several)."},
    {"key": "sanctum_gems", "name": "Radiant and Primal gems", "items": [4902, 4903, 4904, 4905, 4906, 4907, 4908, 4909],
     "who": "aether_sanctum", "switch_rate": "gem.sanctum_drops", "chance_rate": "gem.radiant_normal_chance_bp", "flat": True,
     "source": "SanctumGemLootRule.cs", "text": "Aether Sanctum only. Radiant from normals and elites, Primal from elites and bosses."},
    {"key": "class_field_books", "name": "Class field books", "items": list(range(6540, 6560)), "who": "with_flame_blast",
     "source": "ClassFieldBookLootRule.cs", "text": "Whenever a Flame Blast book drops, a Warrior, Champion or Priest killer also gets their own class's book of the same rank."},
    {"key": "thanksgiving", "name": "Thanksgiving turkey items", "items": [3945, 3946, 3947, 3948], "who": "maps_11_13",
     "chance_rate": "season.thanksgiving_drop_percent", "percent": True, "season": "Thanksgiving",
     "source": "SeasonalEvents.cs", "text": "Any monster on Marathon or Peloponnese while the Thanksgiving season is open."},
    {"key": "christmas", "name": "Antlers", "items": [4005], "who": "christmas_deer",
     "chance_rate": "season.christmas_antler_drop_percent", "percent": True, "season": "Christmas",
     "source": "ChristmasRules.cs", "text": "Little Deer (Athens suburbs) and Vicious Fawn (Sparta suburbs) while Christmas is open."},
    {"key": "spring", "name": "Spring Festival goods and firecrackers", "season": "Spring Festival", "who": "maps_2_4",
     "items": [3963, 3964, 3965, 3966, 3967, 4006, 4034, 4007, 4035, 14041], "chance_rate": "season.spring_goods_percent",
     "rates": ["season.spring_firecracker_percent"], "percent": True, "source": "SpringFestivalRules.cs",
     "text": "Any monster on the two suburbs maps while the Spring Festival is open: one festival good, and a firecracker on its own roll."},
    {"key": "oriental", "name": "Greek Cuisine Recipe", "season": "Oriental Cuisine", "who": "everyone", "items": [3919],
     "chance_rate": "season.oriental_recipe_percent", "percent": True, "source": "OrientalCarnivalSeason.cs",
     "text": "Any monster while the Oriental Cuisine season is open."},
    {"key": "mid_autumn", "name": "Mooncake portions and Delicate Mooncake", "season": "Mid-Autumn", "who": "everyone",
     "items": [3800, 3801, 3802, 3803, 3804, 3805, 3920], "chance_rate": "season.mid_autumn_portion_percent",
     "rates": ["season.mid_autumn_delicate_percent"], "percent": True, "source": "MidAutumnSeason.cs",
     "text": "Any monster while Mid-Autumn is open: one of six portions, and a Delicate Mooncake on its own roll."},
    {"key": "halloween", "name": "Pumpkin Candy and Warrior Soul", "season": "Halloween", "who": "everyone", "items": [4507, 3943],
     "chance_rate": "season.halloween_candy_percent", "rates": ["season.halloween_soul_percent"], "percent": True,
     "source": "HalloweenMayDaySeason.cs", "text": "Any monster while Halloween is open; each item on its own roll."},
    {"key": "easter", "name": "Easter eggs", "season": "Easter", "who": "everyone", "items": [3985, 9009, 9008],
     "chance_rate": "season.easter_eggs_percent", "rates": ["season.easter_egg_percent", "season.easter_strange_egg_percent"],
     "percent": True, "source": "EasterAnniversarySeason.cs", "text": "Any monster while Easter is open; each egg on its own roll."},
    {"key": "anniversary", "name": "Key Pieces", "season": "Anniversary", "who": "maps_11_13", "items": [3995],
     "chance_rate": "season.igg_key_piece_percent", "percent": True, "source": "EasterAnniversarySeason.cs",
     "text": "Any monster on Marathon or Peloponnese while the anniversary is open."},
]
MAGIC_BELL_TEMPLATES = ["A_boss_bull_001", "A_boss_spider_008", "A_boss_wolf_005", "A_boss_amazon_004", "B_boss_dragon_001",
                        "C_boss_centaur_001", "C_boss_stymphalianbird_001", "A_elite_dryad_003", "A_elite_mage_010",
                        "A_elite_robber_004", "A_elite_turtle_002", "A_elite_lion_005", "A_elite_skeleton_014",
                        "B_elite_mage_011", "B_elite_persiawarrior_002"]
CHRISTMAS_DEER = [[1, "A_normal_deer_001"], [4, "A_normal_xedeer_001"]]
AETHER_SANCTUM_MAP = 70
RATE_KEYS = ["drop.chance", "drop.quantity", "drop.max_items", "drop.corpse_max_items", "drop.corpse_pages",
             # the per-rank special drops (MedalLootRule, SanctumGemLootRule, SeasonalEvents): read by drops.js special()
             "medal.drops", "gem.radiant_elite_chance_bp", "gem.primal_elite_chance_bp", "gem.primal_boss_count",
             "season.thanksgiving_card_percent"]


def _have(ctx, t):
    return bool(W._v(ctx, "(SELECT to_regclass('public.%s') IS NOT NULL)" % t))


def _rates(ctx):
    keys = set(RATE_KEYS)
    for s in SPECIALS:
        keys.update(v for k, v in s.items() if k.endswith("_rate"))
        keys.update(s.get("rates") or [])
    if not _have(ctx, "server_rates"):
        return {}
    got = W._q(ctx, "(SELECT coalesce(json_object_agg(rate_key, value), '{}') FROM server_rates WHERE rate_key = ANY(%s))"
               % common.lit("{%s}" % ",".join(sorted(keys))))
    return {k: float(v) for k, v in (got or {}).items()}


def _flat_items():
    """GODSWAR_LOOT_FLAT_CHANCE_ITEMS of the game unit (systemctl show; none on a rig without the unit)."""
    try:
        from . import gm_powers as G, operations as O
        import subprocess
        p = subprocess.run([G.SYSTEMCTL, "show", G.UNIT, "-p", "Environment", "--value"], capture_output=True, text=True, timeout=5)
        raw = dict(O.parse_environment(p.stdout)).get("GODSWAR_LOOT_FLAT_CHANCE_ITEMS") or ""
    except Exception:  # noqa: BLE001 - not on a server with the unit
        return []
    return sorted({int(x) for x in raw.replace(" ", "").split(",") if x.isdigit() and int(x) > 0})


@M.get("index")
def index(ctx):
    mi = MON.build_index(ctx)
    monsters = [{k: m[k] for k in ("key", "name", "rank", "tier", "maps", "map", "section", "level_min", "level_max", "per_map",
                                   "area_loot", "thumb")} for m in mi["monsters"]]
    parts = []
    if _have(ctx, "monster_loot_rules"):
        parts.append("'rules', (SELECT coalesce(json_agg(json_build_array(r.template_key, r.item_id, r.chance_basis_points, "
                     "r.minimum_quantity, r.maximum_quantity, r.enabled, r.roll_profile, r.item_quality, r.item_grade, r.loot_index, r.attribute1 IS NOT NULL) "
                     "ORDER BY r.template_key, r.loot_index), '[]') FROM monster_loot_rules r)")
        parts.append("'tables', (SELECT coalesce(json_object_agg(t.template_key, json_build_array(t.maximum_drops, t.enabled)), "
                     "'{}') FROM monster_loot_tables t)")
    if _have(ctx, "medusa_monster_loot_rules"):
        parts.append("'medusa', (SELECT coalesce(json_agg(json_build_array(l.difficulty, l.template_alias, l.item_id, "
                     "l.chance_basis_points, l.minimum_quantity, l.maximum_quantity, l.enabled, m.monster_level) ORDER BY "
                     "l.difficulty, l.template_alias, l.loot_index), '[]') FROM medusa_monster_loot_rules l LEFT JOIN "
                     "medusa_monster_rules m USING (difficulty, template_alias))")
    if _have(ctx, "event_drop_windows"):
        parts.append("'windows', (SELECT coalesce(json_agg(json_build_object('name', name, 'start', start_utc, 'end', end_utc, "
                     "'enabled', enabled, 'yearly', yearly, 'items', item_ids, 'table', table_key) ORDER BY id), '[]') "
                     "FROM event_drop_windows)")
    if _have(ctx, "drop_tier_overrides"):
        parts.append("'gates', (SELECT coalesce(json_agg(json_build_array(map_id, tier, any_drop_basis_points) ORDER BY map_id, "
                     "tier), '[]') FROM drop_tier_overrides)")
    if _have(ctx, "loot_roll_profiles"):
        parts.append("'profiles', (SELECT coalesce(json_object_agg(profile_key, json_build_array(attribute_weight0, "
                     "attribute_weight1, attribute_weight2, attribute_weight3, attribute_weight4, quality_min, quality_max, "
                     "description)), '{}') FROM loot_roll_profiles)")
    if _have(ctx, "gameplay_world_boss_definitions"):
        parts.append("'world_bosses', (SELECT coalesce(json_agg(json_build_array(b.template_key, b.map_id, b.display_name) "
                     "ORDER BY b.map_id), '[]') FROM gameplay_world_boss_definitions b JOIN gameplay_content_publication p "
                     "ON p.family = 'gameplay' AND p.revision = b.revision)" if _have(ctx, "gameplay_content_publication") else
                     "'world_bosses', (SELECT coalesce(json_agg(DISTINCT jsonb_build_array(template_key, map_id, display_name)), "
                     "'[]') FROM gameplay_world_boss_definitions)")
    d = W._q(ctx, "json_build_object(%s)" % ", ".join(parts)) if parts else {}
    d = d if isinstance(d, dict) else {}
    return {"monsters": monsters, "maps": mi["maps"], "sections": mi["sections"],
            "rules": d.get("rules") or [], "tables": d.get("tables") or {}, "medusa": d.get("medusa") or [],
            "windows": d.get("windows") or [], "gates": d.get("gates") or [], "profiles": d.get("profiles") or {},
            "world_bosses": d.get("world_bosses") or [], "rates": _rates(ctx), "flat_items": _flat_items(),
            "medusa_names": _medusa_names(),
            "specials": SPECIALS, "magic_bell": MAGIC_BELL_TEMPLATES, "christmas_deer": CHRISTMAS_DEER,
            "aether_sanctum_map": AETHER_SANCTUM_MAP,
            "skill_book_chests": _chests(), "tiers": {m["key"]: S.server_tier(m["key"]) for m in monsters}}


def _medusa_names():
    """alias -> in-game name of the Medusa Island monsters (data/medusa-roster.json, shared with the Medusa page)."""
    import os
    try:
        with open(os.path.join(common.HERE, "data", "medusa-roster.json"), encoding="utf-8") as f:
            return {r["alias"]: r["name"] for r in json.load(f).get("roster") or [] if r.get("alias") and r.get("name")}
    except (OSError, ValueError):
        return {}


def _chests():
    """template -> [map, chest item] of the world-boss skill-book chests (SkillBookChestLootRule.Chests)."""
    return CHESTS


CHESTS = {"A_boss_boar_001": [3, 6520], "A_boss_wolf_005": [5, 6520], "A_boss_bull_001": [11, 6520],
          "A_boss_spider_008": [13, 6520], "B_bossB_octopus_001": [12, 6520], "B_bossB_spriggan_001": [14, 6520],
          "A_boss_amazon_004": [16, 6520], "A_boss_mage_018": [18, 6520], "B_boss_cyclops_001": [19, 6520],
          "B_bossB_xerxes_001": [8, 6521], "B_boss_dragon_001": [17, 6521], "B_boss_centaur_001": [15, 6521],
          "A_boss_kingofscorpiondi_001": [9, 6522], "A_boss_long_005": [20, 6522], "C_boss_centaur_001": [7, 6522],
          "A_boss_kingofscorpion_001": [6, 6522], "C_boss_dragon_014": [10, 6523], "C_boss_dragon_002": [22, 6523],
          "C_boss_dragon_013": [21, 6523]}


# =========================================================================== Scale chances (restart lane; can be staged)
# Pick a set of loot-table drops and scale their stored chance by a factor, or by a curve over monster level. Preview
# first; the save writes monster_loot_rules.chance_basis_points only (quantities, items and attributes stay), keeps
# every chance from 0.01% to 100%, and is guarded by the md5 of the chosen rows (changed since preview = refused).
SCALE_MAX_RULES = 5000


def _pick(ctx, b):
    """The loot-table rules the filters choose, with the monsters (and maps) that use each table."""
    f = b.get("filters") or {}
    want_map = None if f.get("map") in (None, "") else W._int(f.get("map"), -1, 255, "map")
    rank = f.get("rank") or ""
    if rank and rank not in ("normal", "elite", "boss", "world_boss"):
        raise common.Bad("Choose a monster rank: normal, elite, boss or world boss.")
    lva = None if f.get("lvA") in (None, "") else W._int(f.get("lvA"), 1, 300, "level from")
    lvb = None if f.get("lvB") in (None, "") else W._int(f.get("lvB"), 1, 300, "level to")
    items = {W._int(x, 1, 2_000_000_000, "item") for x in (f.get("items") or [])}
    rarity = f.get("rarity") or ""
    d = index(ctx)
    wb = {x[0] for x in d["world_bosses"]}
    use = {}                                        # table -> [(monster, map, lvmin, lvmax)]
    for m in d["monsters"]:
        r = "world_boss" if m["key"] in wb else (m["rank"] or "normal")
        per = m.get("per_map") or {}
        for mp in (list(per) or [str(x) for x in m.get("maps") or []]):
            area = "%s@%s" % (m["key"], mp)
            table = area if area in d["tables"] else (m["key"] if m["key"] in d["tables"] else None)
            if not table:
                continue
            lv = [int(x) for x in per.get(mp) or []] or [m.get("level_min") or 0]
            use.setdefault(table, []).append({"key": m["key"], "name": m["name"], "map": int(mp), "rank": r,
                                              "lvmin": min(lv), "lvmax": max(lv)})
    picked = []
    for r in d["rules"]:
        table, item, bp = r[0], int(r[1]), int(r[2])
        users = use.get(table) or []
        ok = [u for u in users if (want_map is None or u["map"] == want_map) and (not rank or u["rank"] == rank)
              and (lva is None or u["lvmax"] >= lva) and (lvb is None or u["lvmin"] <= lvb)]
        if not ok or (items and item not in items):
            continue
        if rarity:
            prof = r[6]
            p = d["profiles"].get(prof) if prof else None
            k = ("rare" if p and not any(p[:3]) else "rolled") if prof else ("fixed" if r[10] else "plain")
            if k != rarity:
                continue
        others = sorted({u["map"] for u in users} - {u["map"] for u in ok})
        picked.append({"table": table, "loot_index": int(r[9]), "item": item, "bp": bp,
                       "level": min(u["lvmin"] for u in ok), "monsters": sorted({u["name"] for u in ok})[:4], "also_maps": others})
    return picked


def _factor(b, level):
    mode = b.get("mode") or "factor"
    if mode == "factor":
        return W._float(b.get("factor"), "factor", 0.0, 100.0)
    pts = b.get("curve") or []
    if not isinstance(pts, list) or not 2 <= len(pts) <= 20:
        raise common.Bad("A level curve needs 2 to 20 points (level, multiplier).")
    pts = sorted((W._int(p[0], 1, 300, "curve level"), W._float(p[1], "curve multiplier", 0.0, 100.0)) for p in pts)
    if level <= pts[0][0]:
        return pts[0][1]
    for (l0, m0), (l1, m1) in zip(pts, pts[1:]):
        if level <= l1:
            return m0 + (m1 - m0) * (level - l0) / float(l1 - l0 or 1)
    return pts[-1][1]


def _plan(ctx, b):
    rows = _pick(ctx, b)
    if len(rows) > SCALE_MAX_RULES:
        raise common.Bad("%d drops chosen: narrow the filters (at most %d at once)." % (len(rows), SCALE_MAX_RULES))
    out = []
    for r in rows:
        new = max(1, min(10000, int(round(r["bp"] * _factor(b, r["level"])))))
        if new != r["bp"]:
            out.append(dict(r, new=new))
    keys = sorted({(r["table"], r["loot_index"]) for r in out})
    part = [("monster_loot_rules", "(template_key, loot_index) IN (%s)" % (", ".join("(%s, %d)" % (common.lit(t), i)
             for t, i in keys) or "(NULL, NULL)"), "template_key, loot_index")]
    return rows, out, part


@M.post("scale/preview")
def scale_preview(ctx):
    rows, out, part = _plan(ctx, ctx.body)
    shared = sorted({r["table"] for r in out if r["also_maps"]})
    return {"chosen": len(rows), "changes": out[:400], "changed": len(out), "tables": len({r["table"] for r in out}),
            "shared_tables": shared[:50], "version": W._version(ctx, part) if out else None}


@M.post("scale/apply")
def scale_apply(ctx):
    rows, out, part = _plan(ctx, ctx.body)
    if not out:
        raise common.Bad("Nothing to change: every chosen chance already has that value.")
    stmts = [W._ver_guard(part, ctx.body.get("version"), "the chosen drops")]
    stmts += ["UPDATE monster_loot_rules SET chance_basis_points = %d, updated_at = now() WHERE template_key = %s AND loot_index = %d"
              % (r["new"], common.lit(r["table"]), r["loot_index"]) for r in out]
    tables = sorted({r["table"] for r in out})
    scopes = [common.scope("monster_loot_rules", "template_key IN (%s)" % ", ".join(common.lit(t) for t in tables))]
    label = "scale %d drop chances in %d loot tables" % (len(out), len(tables))
    return W._write(ctx, scopes, label, stmts, ["monster_loot_rules.chance_basis_points"], guard=["loot"],
                    applies="after_restart", target=label)
