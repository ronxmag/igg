"""modules/maxlab.py - the Build lab (the admin's request E, 8 Dec 2026): a character's maxed stat sheet, or one of the researched
level-200 builds, against an opponent (another build, a character or a monster), with hit, crit and damage both ways, MP
spend against regeneration per rotation, pet skill and mount choices, and the simulator's rules as hints.

Read-only: every route is a GET (open to GMs). The numbers are worked out in the page with the shared combat maths
(static/shared/damage_calc.js, GW.combat); this file only hands over the data:
  * data/maxer-lab.json (built by tools/build_maxer_data.py from tools/maxer-sim and the server's regeneration table;
    the editor never reads tools/ at run time): 38 build sheets in the server's stat layer order, pet skill families,
    mounts and mount gear, class skills (MP, cooldown, cast, stiff), regeneration by level and class;
  * the talent level gate (skills.talent_required_level) and the server's top pet level (published pet settings);
  * a character's sheet: the game server's own calculation (character/stats, W26) when one is connected, else an
    estimate from the stat summary view (no reductions or typed absorb split; said on the page).
"Max this character" on the page calls the Character maxer's own preview/apply routes (maxer.py), which hold every
write check (name typed back, Natural check, Item legality, stack cap 99, the talent level gate, pets to the server's top
level), so this module adds no write route.
"""
import json
import os

from . import common, maxer, skills
from .common import NotFound

M = common.module("maxlab", "Build lab", icon={"sprite": 684}, order=29, status="ready", needs_character=False, parent="players",
                  description="Compare a character or a researched level-200 build with an opponent: hit, crit and damage both ways, MP use, pet skills and mount, with tips. Max a character from here.")

DATA = os.path.join(common.HERE, "data", "maxer-lab.json")
_CACHE = {}

# game server stats read-out (camelCase of CharacterStats) -> build sheet keys (tools/maxer-sim data/builds.json)
SERVER_KEYS = {
    "maxHp": "max_hp", "maxMp": "max_mp", "physicalAttack": "phys_attack", "magicAttack": "magic_attack",
    "physicalDefense": "phys_def", "magicDefense": "magic_def", "hit": "hit", "dodge": "dodge", "critical": "crit",
    "criticalResistance": "crit_res", "ignorePhysicalDefense": "ignore_phys_def_bp", "ignoreMagicDefense": "ignore_magic_def_bp",
    "physicalDamageBonus": "phys_damage_bp", "magicDamageBonus": "magic_damage_bp", "physicalAppendDamage": "phys_append",
    "magicAppendDamage": "magic_append", "criticalDamagePercent": "crit_damage_bp", "criticalDamageFlat": "crit_damage_flat",
    "criticalDamageReduction": "crit_damage_reduction_bp", "criticalDamageFlatReduction": "crit_damage_flat_reduction",
    "physicalDamageReduction": "phys_damage_reduction_bp", "magicDamageReduction": "magic_damage_reduction_bp",
    "physicalFlatAbsorption": "phys_flat_absorb", "magicFlatAbsorption": "magic_flat_absorb", "lifeAbsorption": "life_absorb_bp",
    "lifeAbsorptionFlat": "life_absorb_flat", "damageRebound": "rebound_bp", "damageReboundFlat": "rebound_flat",
    "hpRecovery": "hp_recovery", "mpRecovery": "mp_recovery", "cureBonus": "cure_bonus_bp", "beCureBonus": "be_cure_bonus_bp",
    "basicAttackIntervalMilliseconds": "attack_interval_ms", "basicAttackRange": "attack_range",
}
# character_stat_summary columns -> build sheet keys (the estimate when no game server is connected)
SUMMARY_KEYS = {
    "max_hp": "max_hp", "max_mp": "max_mp", "physical_attack": "phys_attack", "magic_attack": "magic_attack",
    "physical_defense": "phys_def", "magic_defense": "magic_def", "hit": "hit", "dodge": "dodge", "critical": "crit",
    "critical_resistance": "crit_res", "ignore_physical_defense": "ignore_phys_def_bp", "ignore_magic_defense": "ignore_magic_def_bp",
    "physical_damage_bonus": "phys_damage_bp", "magic_damage_bonus": "magic_damage_bp", "physical_append_damage": "phys_append",
    "magic_append_damage": "magic_append", "critical_damage_percent": "crit_damage_bp", "critical_damage_flat": "crit_damage_flat",
    "hp_recovery": "hp_recovery", "mp_recovery": "mp_recovery", "cure_bonus": "cure_bonus_bp", "be_cure_bonus": "be_cure_bonus_bp",
}
WEAPON_INTERVAL = {0: 2000, 1: 2300, 2: 2000, 3: 2200}   # builds-README layer 11 (sword, spear, scepter, wand at the top grade)


def load_data(path=DATA):
    st = os.stat(path)
    if _CACHE.get("key") != (path, st.st_mtime):
        with open(path, encoding="utf-8") as f:
            _CACHE.update(key=(path, st.st_mtime), v=json.load(f))
    return _CACHE["v"]


def talent_gate():
    """[[rank, level needed]] for every rank 1..100 (the page caps the rank field by level with it)."""
    return [[r, skills.talent_required_level(r - 1)] for r in range(1, skills.TALENT_RANK_CAP + 1)]


def from_server(stats):
    out = {}
    for k, v in (stats or {}).items():
        key = SERVER_KEYS.get(k)
        if key and isinstance(v, (int, float)):
            out[key] = v
    return out


def from_summary(row, profession):
    out = {key: int(row.get(col) or 0) for col, key in SUMMARY_KEYS.items()}
    ab = int(row.get("damage_absorb") or 0)       # the view sums every absorb; the server splits it by type (estimate)
    out.update(phys_flat_absorb=ab, magic_flat_absorb=ab, attack_interval_ms=WEAPON_INTERVAL.get(int(profession), 2000))
    return out


def _pet_max(ctx):
    try:
        from . import pets as P
        return int(P.sim_content(ctx.need_rb())["max_level"])
    except Exception:           # noqa: BLE001 - an older database: the server's own constant (PetManagerPlanner)
        return 120


@M.get("data")
def data(ctx):
    """Everything the page draws from: builds, pets, mounts, skills, regeneration, the talent gate, the pet level cap."""
    d = load_data()
    return dict(d, talent_gate=talent_gate(), client_talent_cap=skills.CLIENT_TALENT_CAP, talent_rank_cap=skills.TALENT_RANK_CAP,
                pet_max_level=_pet_max(ctx))


@M.get("characters")
def characters(ctx):
    """Active characters for the picker (name, class, level), highest level first; ?q= filters by name or account."""
    rows = ctx.need_rb().characters(ctx.q("q").strip()[:40])
    out = [{"id": r["id"], "name": r["name"], "account": r.get("username"), "profession": r["profession"], "class": r.get("class"),
            "level": r["level"], "pets": r.get("pets", 0)} for r in rows if r.get("lifecycle_state") in (None, "active")]
    out.sort(key=lambda r: (-int(r["level"] or 0), str(r["name"]).lower()))
    return {"characters": out[:300]}


@M.get(r"sheet/(\d+)")
def sheet(ctx, cid):
    """One character's stat sheet in the build keys: the game server's own numbers when it answers, else the estimate."""
    cid = int(cid)
    rb = ctx.need_rb()
    base = rb.pg.json("(SELECT to_jsonb(r) FROM (SELECT id, name, profession, fighter_job_lv AS level, camp FROM character_base "
                      "WHERE id = %d) r)" % cid)
    if not base:
        raise NotFound("no character %d" % cid)
    from . import character as C
    srv = C.stats(ctx, cid)
    if srv.get("available"):
        st, source = from_server(srv.get("stats")), "The game server's own calculation (%s), without buffs." % (
            "live session" if srv.get("online") else "from level, gear, talents and pets")
    else:
        row = rb.pg.json("(SELECT to_jsonb(s) FROM character_stat_summary s WHERE s.user_id = %d)" % cid) or {}
        st = from_summary(row, base["profession"])
        source = ("Estimate from equipment, talents and skills: no damage reduction, crit-damage reduction, life drain or pet "
                  "merge, and absorb is not split by type. " + (srv.get("why") or "No game server answered."))
    extra = rb.pg.json("""(SELECT json_build_object(
        'talent_min', (SELECT coalesce(min(rank), 0) FROM character_talents WHERE user_id = %(c)d),
        'talent_max', (SELECT coalesce(max(rank), 0) FROM character_talents WHERE user_id = %(c)d),
        'talents', (SELECT count(*) FROM character_talents WHERE user_id = %(c)d),
        'pets', (SELECT count(*) FROM character_pets WHERE user_id = %(c)d),
        'pet_top', (SELECT coalesce(max(level), 0) FROM character_pets WHERE user_id = %(c)d)))""" % {"c": cid})
    lvl = int(base["level"] or 1)
    return {"id": cid, "name": base["name"], "profession": base["profession"], "class": common.CLASS_NAMES.get(int(base["profession"])),
            "level": lvl, "stats": st, "source": source, "server": bool(srv.get("available")), "progress": extra,
            "talent_rank_allowed": maxer.talent_rank_for_level(lvl)}
