"""modules/_b10_applies.py - when a change to a monster or gate setting reaches the game, copied from the admin's B10
catalogue (Development/admin-requests-2026-12-08/B10-catalogue.json, field "applies", snapshot 8 Dec 2026). The editor
on the VPS cannot read Development/, so the rows the Monsters and Times & gates pages show are kept here.

applies: the catalogue's words ("Live", "Server restart", "Code release", ...). chip(): the GW.appliesChip kind.
"""

CATALOGUE = "B10 catalogue, 8 Dec 2026"

ROWS = {
    # ---- monsters (what decides a monster's numbers)
    "monster_spawn_definitions": ("Server restart", "Published spawn points: level and base HP are in each spawn's packet."),
    "gm_monster_spawns": ("Server restart", "GM-added spawn points (their own level and HP)."),
    "gm_monster_spawn_edits": ("Server restart", "GM change of one published spawn: level, HP, attack, defence."),
    "gm_monster_attributes": ("Live", "GM per-map values of a monster type's combat stats."),
    "monster_curves": ("Live", "Per-map stat curves (HP / attack / defence / ratings by level)."),
    "monster_template_percent": ("Live", "Per-monster percent on code-built maps (Atlantis, Wonderland, Medusa)."),
    "monster_combat_balance": ("Server restart", "Crit resistance of chosen bosses."),
    "medusa_monster_rules": ("Server restart", "Medusa Island level and HP per difficulty."),
    "monster.attack_suggested_low_level": ("Live", "Raises the attack of Lv30-109 physical normals on the newer maps."),
    "monster.attack_w23_new_maps": ("Live", "The W23 attack of the newer maps' monsters."),
    "monster.attack_w25_world_bosses": ("Live", "The W25 attack of the world bosses."),
    "formula": ("Code release", "The level formula (MonsterCombatProfileCatalog) for every value no row sets."),
    # ---- kill rewards
    "exp_table": ("Code release", "The original MonsterEXP table x4 (MonsterRewardCatalog.cs)."),
    "monster.exp_rank_multiplier": ("Live", "Elites x5, bosses x20 / x30 / x40 by level."),
    "monster_reward_settings": ("Server restart", "Global EXP multiplier and the level gap that still pays EXP."),
    "exp.monster": ("Live", "Multiplies the character EXP of every kill."),
    "tp.monster": ("Live", "Multiplies the Talent EXP of every kill."),
    "pet.exp_monster": ("Live", "Multiplies the EXP a summoned pet gets from kills."),
    # ---- gates and times
    "level_band_overrides": ("Live", "Level band, opening mode and GM skip per gate."),
    "event_schedule_overrides": ("Live", "Custom weekly opening times per gate."),
    "gm.obey_gates": ("Live", "Makes GM accounts follow the gates."),
    "event.battlefield_minutes": ("Live", "How long each battlefield stays open for entry after its start."),
    "event.battlefield_shift_hours": ("Live", "Moves every battlefield start time by this many hours."),
    "event.pindus_always_open": ("Live", "Opens Pindus at all hours."),
    "event.nimini_always_open": ("Live", "Opens Ni Mini Valley at all hours."),
    "event.lelantine_always_open": ("Live", "Opens the Lelantine Farm at all hours."),
    "battlefield.pindus_band": ("Live", "Chooses who may enter Pindus."),
    "battlefield.pindus_igg_times": ("Live", "Chooses the Pindus opening times."),
    "battlefield.nimini_igg_times": ("Live", "Chooses the Ni Mini Valley opening times."),
    "troy.entry": ("Live", "Opens the way to the Trojan Expedition."),
    "compiled_gates": ("Code release", "The default band and times of every gate (GateCatalog.cs)."),
    "client_text": ("Client publish", "What the game client tells players (its own text files)."),
}

CHIP = {"Live": "hot_reload", "Server restart": "after_restart", "Code release": "never", "Client publish": "never",
        "GM command (instant)": "now", "Mgmt endpoint (instant)": "now", "Not used": "never"}
CHIP_TEXT = {"Live": "live (within seconds)", "Server restart": "after a server restart", "Code release": "code change (server release)",
             "Client publish": "client release", "GM command (instant)": "now", "Mgmt endpoint (instant)": "now",
             "Not used": "not used"}


def info(key):
    """{key, applies, chip, chip_text, what} for one catalogue key (KeyError for a key not copied here)."""
    applies, what = ROWS[key]
    return {"key": key, "applies": applies, "chip": CHIP[applies], "chip_text": CHIP_TEXT[applies], "what": what}


def many(keys):
    return {k: info(k) for k in keys}


def all_rows():
    return {k: info(k) for k in ROWS}
