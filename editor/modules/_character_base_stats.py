"""modules/_character_base_stats.py - B9 (the admin 2026-12-08): the per-character BASE stats of the Character page, their
defaults, how the game builds the real maximum from them, and the stats that have no per-character base at all.
Pure data + helpers for modules/character.py (sheet "base_stats", the "Base stats" panel); unit test:
tests/test_character_base_stats_unit.py.

Verified in the server source (server/src/Godswar.Server, "S/"), 8 Dec 2026:
  * the character row (character_base) holds exactly two base stats: "MaxHP" and "MaxMP". Every character is created
    with 1500 / 177 whatever its class, gender or faction (S/Infrastructure/Characters/
    PostgresCharacterLifecycleCommandExecutor.Create.cs, the INSERT; the column defaults in
    S/State/DatabaseMigrations/LegacySchemaBootstrap.002.sql are the same) and no server path changes them afterwards
    (level-ups re-read the projection, GameClientHandler.LevelUpStats.cs). So the defaults do NOT differ per class.
  * the real maximum: S/State/PostgresCharacterRuntimeItemProjectionSql.cs (+ .DonatorBenefits.cs) sums, over
    all_stat_values, worn gear (equipment_stat_values, quality / enhancement), gear attributes and attribute stones,
    holy stones, talents, the holy-suit set bonus, mount-gear spirits, pet owner-merge and learned pet skills and the
    combat secondaries, then
        max_hp = round((MaxHP + those bonuses) x (1 + donator tier max-HP bonus))
        max_mp = round(MaxMP + those bonuses)
    and the running session adds the guild altar bonus and elemental-resonance passives on top
    (S/Game/CharacterCalculatedStatsProjectionApplier.cs ResolveEffectiveMaximumHealth). Level adds nothing to max HP
    / MP by itself; the character's own learned skills do not either (character_skills is only counted for
    learned_skill_count), and no buff does: the status packet only echoes the computed maximum
    (S/Packets/PacketBuilder.PlayerStatusEffects.cs, its StatusData tail is zeroed). Changing MaxHP / MaxMP therefore
    moves only THIS character's starting point; everything else is added on top, unchanged.
  * every other combat stat (attack, defence, hit, dodge, critical, ...) has NO per-character base: the projection
    starts each one at 0 (COALESCE(stats.x, 0)) and only gear, talents, pets and the rest add to it. They cannot be
    set per player in the database; the B10 catalogue (Development/admin-requests-2026-12-08/B10-catalogue.json,
    row rule.stat_formula) lists the game-wide formula as a code constant.

HOOK for more stats: add a dict to BASE_STATS (a character_base column that is a per-player base) or to NO_BASE (a
stat the game computes with no stored base). The page draws whatever is listed here; a BASE_STATS column must also be
in character.py EDIT so the save route (checks, online refusal, change record, Undo) accepts it.
"""

APPLIES = "Next login"           # the B10 catalogue's "applies" wording; character_base is read at world entry

# per-player base stats stored in character_base. default = what character creation writes (same for every class);
# per_class = {profession: default} only where the game gives classes different starts (none today).
BASE_STATS = [
    {"col": "MaxHP", "label": "Base max HP", "default": 1500, "per_class": None, "pair": "curHP",
     "source": "PostgresCharacterLifecycleCommandExecutor.Create.cs (INSERT ... 1500)",
     "adds": "worn gear, gear attributes and stones, holy stones, talents, holy-suit set bonus, mount-gear spirits, pet "
             "merge and pet skills; then the donator tier's max-HP percentage; in game also the guild altar and "
             "elemental passives"},
    {"col": "MaxMP", "label": "Base max MP", "default": 177, "per_class": None, "pair": "curMP",
     "source": "PostgresCharacterLifecycleCommandExecutor.Create.cs (INSERT ... 177)",
     "adds": "worn gear, gear attributes and stones, holy stones, talents, holy-suit set bonus, mount-gear spirits, pet "
             "merge and pet skills"},
]

# stats the game computes with no stored per-player base (the projection starts them at 0)
NO_BASE = [
    {"key": "physicalAttack", "label": "Physical attack"}, {"key": "magicAttack", "label": "Magic attack"},
    {"key": "physicalDefense", "label": "Physical defence"}, {"key": "magicDefense", "label": "Magic defence"},
    {"key": "hit", "label": "Hit"}, {"key": "dodge", "label": "Dodge"}, {"key": "critical", "label": "Critical"},
    {"key": "criticalResistance", "label": "Critical resistance"}, {"key": "damageAbsorb", "label": "Damage absorb"},
    {"key": "hpRecovery", "label": "HP recovery",
     "note": "plus the game's regeneration table by level and class (PlayerRecoveryCatalog.cs, B10 rule.recovery_table)"},
    {"key": "mpRecovery", "label": "MP recovery",
     "note": "plus the game's regeneration table by level and class (PlayerRecoveryCatalog.cs)"},
]

EXPLAIN = ("Base max HP / MP is this character's own starting point, nothing more. The game adds everything else on "
           "top at login: gear and its attributes and stones, holy stones, talents, the holy-suit set bonus, mounts' "
           "gear spirits and pets; then the donator tier's max-HP percentage; in game also the guild altar and "
           "elemental passives. Talent points (TP) count through the talents they buy. Level adds nothing by itself, "
           "nor do the character's own learned skills, and no timed buff raises max HP or MP on this server. Changing "
           "the base changes only this player; no other character and no game-wide setting moves. Every class starts "
           "with the same 1,500 HP and 177 MP.")


def default_for(col, profession=None):
    for s in BASE_STATS:
        if s["col"] == col:
            pc = s.get("per_class") or {}
            return int(pc.get(int(profession), s["default"])) if profession is not None and pc else int(s["default"])
    raise KeyError(col)


def reset_values(base, cols=None):
    """{col: value} that puts the listed base stats (all when cols is None) back to the creation default. When a base
    changes, HP / MP now is lowered with it if it would sit above the new base (the save route refuses lowering the
    base under HP now: the server would clamp it at login and then fail every logout save). A base already at its
    default is left alone, and so is its HP / MP now."""
    prof = (base or {}).get("profession")
    want = [s for s in BASE_STATS if cols is None or s["col"] in cols]
    out = {}
    for s in want:
        d = default_for(s["col"], prof)
        if int((base or {}).get(s["col"]) or 0) == d:
            continue          # already at the default: HP / MP now is left alone (gear may carry it above the base)
        out[s["col"]] = d
        pair = s.get("pair")
        if pair is not None and int((base or {}).get(pair) or 0) > d:
            out[pair] = d
    return out


def describe(base):
    """The sheet's "base_stats" block: each base stat with its stored value, its default for this class, whether it
    differs, and what is added on top; the no-base stats; the plain explanation."""
    prof = (base or {}).get("profession")
    rows = []
    for s in BASE_STATS:
        d = default_for(s["col"], prof)
        cur = (base or {}).get(s["col"])
        rows.append({"col": s["col"], "label": s["label"], "value": cur, "default": d,
                     "is_default": cur is not None and int(cur) == d, "per_class": bool(s.get("per_class")),
                     "source": s["source"], "adds": s["adds"], "pair": s.get("pair")})
    return {"stats": rows, "no_base": NO_BASE, "explain": EXPLAIN, "applies": APPLIES,
            "per_class_defaults": any(s.get("per_class") for s in BASE_STATS),
            "reset_all": reset_values(base)}
