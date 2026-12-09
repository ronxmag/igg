"""modules/_monster_stats.py - every monster's ACTUAL numbers on every map, and how they move from map to map
(the admin B5, 8 Dec 2026). Used by modules/monsters.py (GET /api/m/monsters/stats) and the Map hub's "Progression" table
(modules/_hub_progression.py).

Nothing is recomputed here: each map's numbers come from modules/curves.py (dots_for = the game server's own maths:
spawn packet level and HP, GM per-map attributes, spawn edits, the W23 / W25 switches, the suggested low-level attack,
crit tuning, passive monsters, curves). This file adds:
  * kill rewards (server Game/MonsterRewardCatalog.cs + MonsterRankExperience.cs + MonsterRewardPolicySnapshot.cs +
    the server_rates multipliers in GameClientHandler.Progression.cs), per kill with no boosts:
        exp     = trunc(rank_step(table[tier-1] x 4) x global_bp / 10000 x exp.monster), at most 100,000,000
        talent  = trunc(10 x global_bp / 10000 x tp.monster)
        pet     = trunc(table[tier-1] x 4 x global_bp / 10000 x pet.exp_monster)        (no rank step)
    tier = the spawn's level (Definition.Tier, 1-200). rank step (switch monster.exp_rank_multiplier >= 1): elite x5, boss
    x20 below Lv100, x30 Lv100-139, x40 from Lv140, pets x1.
  * the map order of the game's progression (the Monsters page's own order) and each map's previous / next map.
  * an in-process cache, keyed on a cheap fingerprint of every table and rate that moves these numbers.
Read-only.
"""
import concurrent.futures as _cf
import threading
import time
from decimal import Decimal, ROUND_DOWN

from . import world as W, curves as C, _monster_sections as SEC, _template_percent as TP, _b10_applies as B10

# Original server MonsterEXP table (MonsterRewardCatalog.cs; tests/test_monster_stats_unit.py checks it against the C#)
EXP_TABLE = [
    20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 32, 33, 34, 35, 36, 37, 38, 39, 40,
    41, 42, 43, 44, 45, 47, 48, 49, 50, 51, 52, 53, 54, 56, 57, 58, 59, 60, 61, 62,
    64, 65, 66, 67, 68, 69, 71, 72, 73, 74, 75, 77, 78, 79, 80, 81, 83, 84, 85, 86,
    88, 89, 90, 91, 93, 94, 95, 96, 98, 99, 100, 101, 103, 104, 105, 106, 108, 109, 110, 111,
    113, 114, 115, 117, 118, 119, 120, 122, 123, 124, 126, 127, 128, 130, 131, 132, 134, 135, 136, 137,
    139, 140, 141, 143, 144, 145, 147, 148, 149, 151, 152, 154, 155, 156, 158, 159, 160, 162, 163, 164,
    166, 167, 168, 170, 171, 173, 174, 175, 177, 178, 179, 181, 182, 184, 185, 186, 188, 189, 191, 192,
    193, 195, 196, 198, 199, 200, 202, 203, 205, 206, 208, 209, 210, 212, 213, 215, 216, 217, 219, 220,
    222, 223, 225, 226, 228, 229, 230, 232, 233, 235, 236, 238, 239, 241, 242, 243, 245, 246, 248, 249,
    251, 252, 254, 255, 257, 258, 260, 261, 263, 264, 265, 267, 268, 270, 271, 273, 274, 276, 277, 279,
]
CAPTURED_MULTIPLIER = 4
TALENT_PER_KILL = 10
MAX_AWARD = 100_000_000
RATE_KEYS = ("exp.monster", "tp.monster", "pet.exp_monster", "monster.exp_rank_multiplier")
STAT_KEYS = ("hp", "physical_attack", "magic_attack", "physical_defense", "magic_defense", "hit", "dodge", "critical",
             "critical_resistance")
ATLANTIS_SCENARIO = {"party_level": 150, "party_size": 5}
WONDERLAND_SCENARIO = {"camp": "athens"}
TTL = 600            # seconds: a cached answer is rebuilt at the latest after 10 minutes even if the fingerprint missed a change


# ---------------------------------------------------------------------------------------------------------- rewards
def tier_of(level):
    return max(1, min(len(EXP_TABLE), int(level or 1)))


def base_exp(level):
    return EXP_TABLE[tier_of(level) - 1] * CAPTURED_MULTIPLIER


def boss_band(level):
    return 20 if level < 100 else 30 if level < 140 else 40


def rank_step(rank, pet, level, switch_on=True):
    """MonsterRankExperience.Current (1 when the switch is off)."""
    if not switch_on or pet:
        return 1
    if rank == "boss":
        return boss_band(min(int(level or 1), 10_000))
    return 5 if rank == "elite" else 1


def _global(v, global_bp):
    """MonsterRewardPolicySnapshot.ApplyExperienceMultipliers with no boosts: v x 10000 x global / 10^8."""
    if v <= 0:
        return 0
    return min(v * 10_000 * int(global_bp) // 100_000_000, 2_147_483_647)


def _rate(v, rate, maximum=2_147_483_647):
    """ServerRates.Multiply: truncate(v x rate), capped."""
    rate = Decimal(str(rate))
    if rate == 1 or v <= 0:
        return v
    s = int((Decimal(v) * rate).to_integral_value(ROUND_DOWN))
    return 0 if s <= 0 else min(s, maximum)


def kill_reward(level, rank, pet, rates, global_bp=10_000):
    """{exp, talent, pet, step, stock}: one kill, no boosts, a character inside the level-gap rule."""
    on = float(rates.get("monster.exp_rank_multiplier", 1)) >= 1
    step = rank_step(rank, pet, level, on)
    stock = base_exp(level)
    exp = stock * step if step > 1 else stock
    exp = min(exp, 2_147_483_647)
    return {"exp": _rate(_global(exp, global_bp), rates.get("exp.monster", 1), MAX_AWARD),
            "talent": _rate(_global(TALENT_PER_KILL, global_bp), rates.get("tp.monster", 1)),
            "pet": _rate(_global(stock, global_bp), rates.get("pet.exp_monster", 1), MAX_AWARD),
            "step": step, "stock": stock}


# ---------------------------------------------------------------------------------------------------------- one map
def _settings(ctx):
    rates = C._rates(ctx, list(RATE_KEYS))
    gbp = C._maybe(ctx, "(SELECT global_experience_multiplier_basis_points FROM monster_reward_settings LIMIT 1)", 10_000)
    return rates, int(gbp or 10_000)


SCENARIO_TEXT = {
    "atlantis": "Atlantis builds its monsters for the party: shown for a party of %(party_size)d with highest level %(party_level)d.",
    "wonderland": "Wonderland's monsters are set in the server code per island (Athens side shown).",
    "medusa": "Medusa Island: level and HP from its rules per difficulty; attack, defence and ratings are fixed in the server code.",
}


def map_rows(ctx, mid, rates, gbp):
    """One row per monster type and level on map `mid`, with today's numbers and where each fixed value comes from."""
    kind = C.kind_of(mid)
    curves = C._curve_dict(C._curve_rows(ctx, mid))
    opts = dict(ATLANTIS_SCENARIO, **WONDERLAND_SCENARIO)
    dots = []
    if kind == "medusa":
        for dif in C.MEDUSA_MAPS[int(mid)]:
            dots += [dict(d, _dif=dif) for d in C.dots_for(ctx, mid, curves, dict(opts, difficulty=dif))]
    else:
        dots = C.dots_for(ctx, mid, curves, opts)
    if kind != "spawns":
        dots = TP.apply_to_dots(ctx, mid, dots)
    out = []
    for d in dots:
        now, base = d.get("now") or {}, d.get("base") or {}
        level = int(d.get("level") or now.get("level") or 1)
        shown = now.get("level")
        rw = kill_reward(level, d.get("rank") or "normal", bool(d.get("pet")), rates, gbp)
        r = {"map": int(mid), "kind": kind, "template": d.get("template"), "name": d.get("name") or d.get("template"),
             "rank": d.get("rank") or "normal", "pet": bool(d.get("pet")), "passive": bool(d.get("passive")),
             "magic": bool(d.get("magic")), "level": level, "count": int(d.get("count") or 1),
             "exp": rw["exp"], "talent": rw["talent"], "pet_exp": rw["pet"], "exp_step": rw["step"], "exp_stock": rw["stock"],
             "fixed": {k: (v or {}).get("text") for k, v in (d.get("fixed") or {}).items()},
             "fixed_kind": {k: (v or {}).get("kind") for k, v in (d.get("fixed") or {}).items()},
             "curved": sorted(k for k in STAT_KEYS if k in now and k in base and now.get(k) != base.get(k)),
             "gm_spawn": bool(d.get("gm_spawn")), "note": d.get("note")}
        for k in STAT_KEYS:
            r[k] = now.get(k)
        if kind == "medusa":
            r["difficulty"] = C.DIFFICULTY.get(d.get("_dif"))
        if "damage_pct" in now:
            r["damage_pct"] = now.get("damage_pct")
        if shown is not None and int(shown) != level:
            r["level_shown"] = int(shown)        # a GM attribute row's level: the client shows it, EXP follows the spawn
        out.append(r)
    return out


# ---------------------------------------------------------------------------------------------------------- all maps
def _fingerprint(ctx):
    parts = []
    for t in ("gm_monster_attributes", "gm_monster_spawn_edits", "gm_monster_spawns", "monster_curves", "monster_template_percent",
              "medusa_monster_rules"):
        parts.append("coalesce((SELECT count(*)::text || '@' || coalesce(max(updated_at)::text, '') FROM public.%s), '')" % t)
    parts.append("coalesce((SELECT max(revision)::text FROM monster_content_publication), '')")
    parts.append("coalesce((SELECT string_agg(rate_key || '=' || value::text, ',' ORDER BY rate_key) FROM server_rates WHERE "
                 "rate_key LIKE 'monster.%' OR rate_key IN ('exp.monster', 'tp.monster', 'pet.exp_monster')), '')")
    parts.append("coalesce((SELECT string_agg(to_jsonb(s)::text, ',') FROM monster_reward_settings s), '')")
    try:
        return W._v(ctx, "md5(%s)" % " || '|' || ".join(parts))
    except Exception:          # noqa: BLE001 - a table an older database lacks: no caching then
        return None


_CACHE = {}
_LOCK = threading.Lock()


def _map_ids(ctx):
    return [int(m["map_id"]) for m in C.maps(ctx)["maps"]]


def build(ctx):
    rates, gbp = _settings(ctx)
    ids = _map_ids(ctx)
    rows, errors = [], {}
    with _cf.ThreadPoolExecutor(max_workers=6) as ex:
        futs = {ex.submit(map_rows, ctx, mid, rates, gbp): mid for mid in ids}
        for f in _cf.as_completed(futs):
            try:
                rows += f.result()
            except Exception as e:        # noqa: BLE001 - one broken map must not hide the others
                errors[futs[f]] = "%s: %s" % (type(e).__name__, e)
    maps = order_maps(ctx, rows)
    return {"maps": maps, "rows": rows, "errors": {str(k): v for k, v in errors.items()},
            "rates": dict(rates, global_bp=gbp),
            "scenario": {k: (v % ATLANTIS_SCENARIO if "%" in v else v) for k, v in SCENARIO_TEXT.items()},
            "applies": B10.many(["monster_spawn_definitions", "gm_monster_spawns", "gm_monster_spawn_edits", "gm_monster_attributes",
                                 "monster_curves", "monster_template_percent", "monster_combat_balance", "medusa_monster_rules",
                                 "formula", "exp_table", "monster.exp_rank_multiplier", "monster_reward_settings", "exp.monster",
                                 "tp.monster", "pet.exp_monster", "monster.attack_suggested_low_level",
                                 "monster.attack_w23_new_maps", "monster.attack_w25_world_bosses"]),
            "catalogue": B10.CATALOGUE, "built": time.strftime("%Y-%m-%d %H:%M:%S")}


def stats(ctx, fresh=False):
    """The whole answer, from the cache when nothing that moves the numbers changed (and it is under TTL old)."""
    fp = _fingerprint(ctx)
    key = (getattr(W._rb(ctx), "db", None), fp)
    with _LOCK:
        hit = _CACHE.get("v")
    if hit and not fresh and fp is not None and hit[0] == key and time.time() - hit[1] < TTL:
        return hit[2]
    d = build(ctx)
    with _LOCK:
        _CACHE["v"] = (key, time.time(), d)
    return d


# ---------------------------------------------------------------------------------------------------------- order
def _median(levels):
    s = sorted(levels)
    return s[len(s) // 2] if s else None


def order_maps(ctx, rows):
    """Every map with rows, in the game's progression order: section, then towns first, then median level, then id
    (the Monsters page's own order). Each gets level min / median / max (weighted by spawn count) and its index."""
    per = {}
    for r in rows:
        per.setdefault(r["map"], []).extend([r["level"]] * max(1, min(int(r["count"]), 500)))
    out = []
    for mid, lv in per.items():
        info = SEC.map_info(mid)
        name = C.MEDUSA_NAMES.get(mid) or SEC.section_name(mid)
        if not name:
            try:
                name = W._map_name(ctx, mid)
            except Exception:       # noqa: BLE001 - names are cosmetic
                name = None
        info.update(name=name or info["name"], kind=C.kind_of(mid), level_min=min(lv), level_max=max(lv), level_median=_median(lv),
                    types=len({r["template"] for r in rows if r["map"] == mid}))
        out.append(info)
    return sort_maps(out)


def sort_maps(maps):
    maps = sorted(maps, key=lambda m: (SEC.SECTION_ORDER[m["section"]], not m.get("town"), m.get("level_median") or 0, m["id"]))
    for i, m in enumerate(maps):
        m["index"] = i
    return maps


def neighbours(maps, mid):
    """(previous, next) map of `mid` inside its own section in progression order, towns skipped; None at an end."""
    me = next((m for m in maps if m["id"] == int(mid)), None)
    if me is None:
        return None, None
    same = [m for m in maps if m["section"] == me["section"] and (not m.get("town") or m["id"] == me["id"])]
    i = same.index(me)
    return (same[i - 1] if i > 0 else None), (same[i + 1] if i + 1 < len(same) else None)


def rank_summary(rows):
    """{rank: {types, level_median, hp, physical_attack, physical_defense, exp}} medians over the rows of one map."""
    out = {}
    for rank in ("normal", "elite", "boss"):
        rs = [r for r in rows if r["rank"] == rank and not r["pet"]]
        if not rs:
            continue
        o = {"types": len({r["template"] for r in rs}), "level_median": _median([r["level"] for r in rs])}
        for k in ("hp", "physical_attack", "magic_attack", "physical_defense", "magic_defense", "exp"):
            vals = [r[k] for r in rs if r.get(k) is not None]
            o[k] = _median(vals)
        out[rank] = o
    return out
