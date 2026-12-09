"""Respawn tiers (E1, reworked for B4 on 8 Dec 2026): how fast normal and elite monsters come back, per map or for all maps.

The save / delete / reload / overview routes come from _tier_overrides (shared with Map drop rules). This file adds what
the reworked page needs to explain a tier in plain words:
  GET facts              the background timers (corpse, default respawn), the order the server decides in, and which
                         maps never respawn
  GET monsters/<map>     the monsters of one map by tier, each flagged when it ignores the tier rule (own timer)

How the server decides a monster's respawn (Game/MonsterRespawnPolicy.cs:125-183, World/Systems/Monsters/
MonsterEcsMutationSystems.cs:106-135): spy invasion -> world boss -> wild pet / Treasure Land capture -> Mycenae big boss
-> tier rule (this map's row, else the all-maps row; normal and elite only, drawn fresh at each kill, never under 15 s)
-> the fixed timers in OWN_TIMERS -> 10 s default. A monster never comes back before its corpse is gone (5 s, or 20 s
when it had loot), so a 10 s respawn after a looted kill is really 20 s.
"""
from . import world as W
from ._tier_overrides import register, SPAWN_SOURCES

M = register('respawn')

CORPSE_SECONDS = 5           # Game/MonsterMapRuntime.cs:25
CORPSE_LOOT_SECONDS = 20     # Game/GameSessionRegistry.MonsterLoot.cs:21
DEFAULT_SECONDS = 10         # Game/MonsterMapRuntime.cs:26
MIN_RULE_SECONDS = 15        # Application/Npc/NpcContentOverrides.cs:156

# Instance runs build their monsters once (respawn "never"): Medusa, Atlantis, Wonderland, Bay Under Attack, Titans,
# Hemlock (Game/MapInstance.MedusaMonsterAttachment.cs:211, Game/GameSessionRegistry.WorldRouting.cs:441-449).
NEVER_MAPS = {200: "Medusa Island", 204: "Medusa Island", 205: "Atlantis", 207: "Wonderland", 208: "Bay Under Attack",
              209: "Bay Under Attack", 41: "Isles of the Titans", 43: "Hemlock Island"}

# The training grounds never respawn while the rate instance.training_one_clear is 1 (Game/GameSessionRegistry.WorldRouting.cs:441-449).
TRAINING_MAPS = {210: "Trials of Hercules", 201: "Warriors' Training Ground 1", 202: "Warriors' Training Ground 2",
                 203: "Warriors' Training Ground 3", 206: "Warriors' Training Ground 4"}


def never_maps(ctx):
    """{map id: name} of maps whose monsters never come back, with the training grounds while one-clear is on."""
    out = dict(NEVER_MAPS)
    try:
        on = W._v(ctx, "(SELECT value FROM server_rates WHERE rate_key = 'instance.training_one_clear')")
    except Exception:            # noqa: BLE001 - no rates table: the server default is on
        on = 1
    if on is None or float(on) == 1:
        out.update(TRAINING_MAPS)
    return out


_LELANTINE_DOGS = {"A_normal%s_%s_001" % (k, s) for k in "ABCD" for s in ("male", "famale")}   # LelantineFarmDogPolicy.cs:16
_SPIES = {"A_normals_greecewarrior_002", "A_normals_greecewarrior_004", "A_normals_greecewarrior_012",   # SpyInvasionPolicy.cs:23
          "A_normalsA_greecewarrior_002", "A_normalsB_greecewarrior_002", "A_normals_greecewarrior_001",
          "A_normals_greecewarrior_003", "A_normals_greecewarrior_008", "A_normalsA_greecewarrior_001",
          "A_normalsB_greecewarrior_001"}
_WILD_PETS = {(2, "A_normal_female_001"), (2, "A_normal_male_001"), (3, "A_normal_male_001"), (4, "A_normal_female_001"),  # WildPetCapturePolicy.cs:27-42
              (4, "A_normal_male_001"), (5, "A_normal_female_001"), (11, "A_normal_male_001"), (13, "A_normal_female_001"),
              (16, "A_normal_female_001"), (16, "A_normal_male_001"), (18, "A_normal_female_001"), (18, "A_normal_male_001")}

# (map, keys or None = every monster of that tier on the map, tier or None, timer text, why). Mirror of the authored
# cadences in Game/MonsterRespawnPolicy.cs:25-77 and the policies it calls; keep in step with the server.
OWN_TIMERS = [
    (8, {"B_eliteB_stymphalianbird_001"}, None, "1 h", "Thermopylae's field elite has its own one-hour timer."),
    (42, _LELANTINE_DOGS, None, "60 s", "Lelantine Farm dogs come back a minute after they are caught or killed."),
    (42, {"A_elite_wolf_004", "B_eliteA_wolf_004", "B_eliteB_wolf_004", "A_elite_wolf_005", "B_elite_wolf_005"}, None, "2 min",
     "Lelantine Farm elites wait two minutes."),
    (210, None, "elite", "once per run", "Trials of Hercules elites appear once per run."),
    (201, None, "elite", "once per run", "Warriors' ground elites appear once per run."),
    (202, None, "elite", "once per run", "Warriors' ground elites appear once per run."),
    (203, None, "elite", "once per run", "Warriors' ground elites appear once per run."),
    (206, None, "elite", "once per run", "Warriors' ground elites appear once per run."),
    (6, {"A_elite_Ahrimanm_001", "A_elite_greecewarriorm_001", "A_elite_GuardCaptainm_001", "A_elite_FireDragonm_001"}, None,  # MycenaeBossPolicy.cs:24-29
     "30-60 min", "A Mycenae big boss: a new random 30 to 60 minutes after every kill."),
    (70, {"B_eliteAS_persiawarrior_001", "B_eliteAS_persiawarrior_002", "B_eliteAS_persiawarrior_003",   # AetherSanctumPolicy.cs:34-38
          "B_eliteAS_persiawarrior_005"}, None, "15 min", "Aether Sanctum elites wait 15 minutes."),
]


def tier_of(key):
    """the server's tier: by the template key (Application/Npc/NpcContentOverrides.cs:114-117)."""
    k = (key or "").lower()
    return "boss" if "_boss" in k else "elite" if "_elite" in k else "normal"


def own_timer(mid, key, tier):
    """(timer, why) when this monster ignores the tier rule, else None."""
    if tier == "boss":
        return ("own", "Bosses keep their own timer: tier rules never touch them.")
    if mid in (0, 1) and key in _SPIES:
        return ("next wave", "A spy: while the spy invasion is on it comes back with the next wave.")
    if (mid, key) in _WILD_PETS:
        return ("5 min", "A wild baby pet: while pet capture is on it waits 5 minutes.")      # WildPetCapturePolicy.cs:114
    for m, keys, t, timer, why in OWN_TIMERS:
        if m == mid and ((keys and key in keys) or (keys is None and t == tier)):
            return (timer, why)
    return None


@M.get("facts")
def facts(ctx):
    return {"corpse": CORPSE_SECONDS, "corpse_loot": CORPSE_LOOT_SECONDS, "default": DEFAULT_SECONDS, "min_rule": MIN_RULE_SECONDS,
            "never_maps": {str(k): v for k, v in never_maps(ctx).items()},
            "order": [
                ["Spies", "During a spy invasion a killed spy comes back with the next wave."],
                ["World bosses", "Each world boss has its own long timer (Server rates)."],
                ["Capturable pets", "Wild baby pets and Treasure Land bosses wait their own time while capture is on."],
                ["Mycenae big bosses", "A new random 30 to 60 minutes after each kill."],
                ["Respawn tier rule", "This map's rule, else the All maps rule: a random time between the minimum and the maximum, drawn again at every kill. Normal and elite only."],
                ["Fixed timers", "A few monsters have their own timer built into the game (farm dogs, training-ground elites, Sanctum elites ...)."],
                ["Default", "Everything else: 10 seconds."],
            ]}


@M.get(r"monsters/(-?\d+)")
def monsters(ctx, mid):
    """{normal: [...], elite: [...], boss: [...]} for one map: name, key, count, own timer."""
    mid = W._int(mid, 0, 255, "map")
    have = [sql for table, sql in SPAWN_SOURCES if W._v(ctx, "(SELECT to_regclass('public.%s') IS NOT NULL)" % table)]
    out = {"normal": [], "elite": [], "boss": []}
    if not have:
        return {"map_id": mid, "tiers": out, "never": never_maps(ctx).get(mid)}
    rows = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('key', k, 'n', n) ORDER BY n DESC, k), '[]') FROM (SELECT s.k, count(*) n "
                     "FROM (%s) s(map_id, k) WHERE s.map_id = %d GROUP BY 1) x)" % (" UNION ALL ".join(have), mid))
    for r in rows:
        key = r["key"] or ""
        tier = tier_of(key)
        own = own_timer(mid, key, tier)
        out[tier].append({"key": key, "name": ctx.catalog.name("monster", key) or key, "count": r["n"],
                          "own": own[0] if own else None, "why": own[1] if own else None})
    return {"map_id": mid, "tiers": out, "never": never_maps(ctx).get(mid)}

