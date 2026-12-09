"""modules/_hub_instances.py - "Instances & events" in the Map hub (editor overhaul B2, 8 Dec 2026).

Medusa Island had its own page while Atlantis, Wonderland, the battlefields and the timed events were spread over
World > Dungeon entries, EXP events, Calendar, Events & notices, Gates and Server rates. This part brings them into one
system: every instance and timed event is one entry of INSTANCES below, and the hub shows each one the same way:

  schedule | entry rules | monsters | rewards | background settings (corpses, respawn, timers)

Every fact says where its value lives:
  * "table"  - a settings table the editor already writes (entries per day, Medusa rules, respawn tier rows, gates);
  * "rate"   - a server_rates row (hot: the server re-reads them within seconds); edited through /api/m/rates/save;
  * "fixed"  - a constant compiled into the game server. Shown read-only ("needs a server change"), never faked.
               The file:line of each is kept in the comment beside it and in
               Development/editor-overhaul-2026-12-08/instances/HARDCODED.md (candidates to turn into data).

Routes (GET /api/m/hub/instances/...):
  instances/list            every instance/event with its live values (the hub's table tab)
  instances/one/<key>       one entry in full (the drawer): monsters, rewards, rates, catalogue rows
  POST instances/entries    entries per day for ANY instance kind in the table (World > Dungeon entries' own save
                            route only accepts kinds 1-3); controller-only by default.
Map layer "instances": on a map that belongs to an instance or event, its summary (the hub draws a badge + drawer).

SETTINGS_HOOK: rows of the B10 catalogue of changeable settings (data/instances-settings.json, rebuilt by
tools/build_instance_settings.py). Each instance lists the catalogue rows that match its `words`; add more rows to the
JSON (or entries to EXTRA_SETTINGS) and they appear in the drawer under "More settings" with no code change.
"""
import json
import os
import time

from . import common, hub, world as W
from . import _monster_sections as S
from .common import Bad, NotFound

HERE = os.path.dirname(os.path.abspath(__file__))
SETTINGS_FILE = os.path.join(os.path.dirname(HERE), "data", "instances-settings.json")

# ----------------------------------------------------------------------------------------------- background (all maps)
# Paths relative to server/src/Godswar.Server.
BACKGROUND = [
    # Game/MonsterMapRuntime.cs:25 DefaultCorpseDespawnDelay
    {"label": "Corpse stays (nothing to loot)", "value": "5 s", "seconds": 5, "source": "fixed",
     "help": "How long a dead monster's body stays when it dropped nothing."},
    # Game/GameSessionRegistry.MonsterLoot.cs:21 CorpseWithLootMilliseconds (each loot page restarts it, :485)
    {"label": "Corpse stays (with loot)", "value": "20 s", "seconds": 20, "source": "fixed",
     "help": "How long a body with loot stays. Only the killer can loot it, for the whole time. Each new loot page starts the 20 seconds again."},
    # Game/MonsterMapRuntime.cs:26 DefaultRespawnDelay
    {"label": "Default respawn", "value": "10 s", "seconds": 10, "source": "fixed",
     "help": "A monster with no respawn rule and no timer of its own comes back 10 seconds after it dies, but never before its body is gone."},
    # Application/Npc/NpcContentOverrides.cs:156 (lower saved minimums are raised to 15 s)
    {"label": "Shortest respawn rule", "value": "15 s", "seconds": 15, "source": "fixed",
     "help": "A respawn tier rule can never bring a monster back sooner than 15 seconds."},
]
BACKGROUND_RATES = ["drop.corpse_max_items", "drop.corpse_pages"]


def fx(label, value, help_text=None):
    """a fact fixed in the server (read-only)."""
    return {"label": label, "value": value, "source": "fixed", "help": help_text}


# ----------------------------------------------------------------------------------------------- the registry
# One dict per instance or timed event. Keys:
#   key, name, kind (instance | battlefield | event), maps, blurb
#   entry_kinds: legacy_instance_settings.instance_kind values; entry_medusa: True for medusa_instance_settings
#   gates: level_band_overrides gate keys (prefix match when ending with "_"); activity: event_schedule_overrides.activity
#   rates: server_rates keys (prefix match when ending with "." or "_")
#   schedule / entry / monsters / rewards / respawn: lists of facts (fx(...)); monsters_from: medusa | atlantis |
#   wonderland | spawns; edit: [(label, hash link, help)]; words: catalogue matching words for SETTINGS_HOOK.
INSTANCES = [
    {"key": "medusa", "name": "Medusa Island", "kind": "instance", "maps": [204, 200],
     "blurb": "Party dungeon in three difficulties (Normal on its own map, Enhanced and Mythic on the other). Score points by killing; finish by beating Medusa.",
     "entry_medusa": True, "gates": ["instance.medusa"], "rates": ["instance.medusa_honor", "medusa."],
     "schedule": [fx("Run length", "40 min"),                                   # MedusaIslandPolicy.cs:26
                  fx("Open", "any time")],
     "entry": [fx("Level", "90-200 (a Gates rule can change it)"),           # MedusaIslandPolicy.cs:12
               fx("Party", "1-5 players"),                                     # MedusaIslandPolicy.cs:21-22
               fx("Daily entries", "shared by all three difficulties")],
     "monsters_from": "medusa",
     "monsters": [fx("Monster HP per difficulty", "Normal x1, Enhanced x2, Mythic x5"),  # MedusaIslandEncounterPolicy.cs:28,42,56
                  fx("Which monsters and where", "fixed list (levels, HP, score, speed and drops are editable)")],
     "rewards": [fx("Score to win", "3,000"),                                  # MedusaIslandPolicy.cs:24
                 {"label": "Honour table and titles", "value": "editable per difficulty", "source": "table",
                  "link": "#/world/medusa"}],
     "respawn": [fx("Respawn", "never: each monster once per run"),         # MapInstance.MedusaMonsterAttachment.cs:211
                 {"label": "Corpse times", "value": "per monster (with and without loot)", "source": "table", "link": "#/world/medusa"}],
     "edit": [("Monsters, drops, honour and titles", "#/world/medusa", "Medusa's monster levels, HP, score, corpse times, drops, the honour table and the six titles.")],
     "words": ("medusa",)},
    {"key": "atlantis", "name": "Atlantis", "kind": "instance", "maps": [205],
     "blurb": "Party dungeon in waves: five stages of five groups. Clear them all within the time.",
     "entry_kinds": [1], "gates": ["instance.atlantis"], "rates": ["instance.atlantis_", "atlantis."],
     "schedule": [fx("Run length", "40 min"),                                  # AtlantisEncounterPolicy.cs:9
                  fx("Open", "any time")],
     "entry": [fx("Level", "90-200 (a Gates rule can change it)"),           # InstanceCallerProtocol.cs:614-615
               fx("Paid retry price", "1 Opal per retrying member")],       # LegacyInstanceOpalPaymentContracts.cs:8-9
     "monsters_from": "atlantis",
     "monsters": [fx("Waves", "25 waves, 245 monsters")],                   # AtlantisWavePlan.cs:27-31
     "rewards": [fx("Full clear", "2,800 Honour at 850 team points"),       # AtlantisCompletionRewardContracts.cs:32-35
                 fx("Unfinished run", "Honour by team score")],
     "respawn": [fx("Respawn", "never: each wave once per run")],
     "words": ("atlantis",)},
    {"key": "wonderland", "name": "Wonderland", "kind": "instance", "maps": [207],
     "blurb": "Eight islands, each with a boss. Medals per island; a treasure window after the last one.",
     "entry_kinds": [2], "gates": ["instance.wonderland"], "rates": ["instance.wonderland_", "event.wonderland_close_hour"],
     "schedule": [fx("Open", "every day until the closing hour (a server rate)"),
                  fx("Run length", "40 min"),                                  # WonderlandEncounterPolicy.cs:16-20
                  fx("Treasure window after the clear", "5 min"),          # WonderlandCompletionPolicy.cs:7
                  fx("Leave countdown", "30 s")],                            # WonderlandCompletionPolicy.cs:11
     "entry": [fx("Level", "120-200 (a Gates rule can change it)")],         # InstanceCallerProtocol.cs:600-601
     "monsters_from": "wonderland",
     "monsters": [fx("Monster plan", "fixed list per island (HP and damage per island are rates)")],
     "rewards": [fx("Medals", "per island, more on later islands")],        # WonderlandMedalPolicy.cs:24-26
     "respawn": [fx("Respawn", "never"), fx("Boss corpse", "20 s")],          # WonderlandBossLootPolicy.cs:6
     "words": ("wonderland",)},
    {"key": "harbor", "name": "Bay Under Attack", "kind": "instance", "maps": [208, 209],
     "blurb": "Defend the harbour for 30 minutes. Killing Christina ends the run. Leaders level 70+ go to the harder map.",
     "entry_kinds": [3], "gates": ["instance.harbor_attack"], "rates": ["instance.harbor_attack_"],
     "schedule": [fx("Open", "any time"), fx("Run length", "30 min"), fx("Leave countdown", "30 s")],  # HarborAttackPolicy.cs:17,32
     "entry": [fx("Level", "50-90 (a Gates rule can change it)"),           # InstanceCallerProtocol.cs:184-187
               fx("Party", "at least 3"),                                     # InstanceCallerProtocol.cs:191-194
               fx("Harder map from leader level", "70")],
     "monsters_from": "spawns",
     "monsters": [fx("Score", "boss 50, elite 10, normal 1")],                # HarborAttackContentPolicy.cs
     "rewards": [{"label": "Completion EXP", "value": "a server rate", "source": "rate"}],
     "respawn": [fx("Respawn", "never")],
     "edit": [("Monsters on the map", "#/world/gm?map=208", "These monsters are GM spawn rows: move, switch off or change them there.")],
     "words": ("harbor", "bay under")},
    {"key": "hercules", "name": "Trials of Hercules", "kind": "instance", "maps": [210],
     "blurb": "The Training Ground: score points against the clock, with bonus waves.",
     "entry_kinds": [10], "gates": ["instance.training_ground"], "rates": ["instance.training_", "instance.hercules_"],
     "schedule": [fx("Open", "any time"), fx("Run length", "30 min"), fx("Fast clear", "22.5 min")],  # TrainingGroundPolicy.cs:47,55
     "entry": [fx("Level", "60-200"), fx("Party", "1-5 players")],          # InstanceCallerProtocol.TrainingGround.cs:38-54
     "monsters_from": "spawns",
     "monsters": [fx("Points to clear", "300 (one full clear when 'monsters once per run' is on)"),  # TrainingGroundPolicy.cs:64
                  fx("Points", "elite 10, normal 1")],
     "rewards": [{"label": "Run rewards", "value": "EXP and talent points per finished run", "source": "table"}],
     "respawn": [fx("Elites", "once per run"), fx("Normal monsters", "10 s unless 'monsters once per run' is on")],
     "words": ("hercules", "training ground")},
    {"key": "warriors", "name": "Warriors' Training Grounds", "kind": "instance", "maps": [201, 202, 203, 206],
     "blurb": "Four short training grounds from level 40, 60, 80 and 91.",
     "entry_kinds": [21, 22, 23, 24], "gates": ["instance.warrior_training_"], "rates": ["instance.warrior_training_entry"],
     "schedule": [fx("Open", "any time"), fx("Run length", "20 min"), fx("Fast clear", "15 min")],    # WarriorTrainingGroundPolicy.cs:49-58
     "entry": [fx("Lowest level", "40 / 60 / 80 / 91")],                       # WarriorTrainingGroundPolicy.cs:79-89
     "monsters_from": "spawns",
     "monsters": [fx("Points", "normal 1, elite 5, boss 10; 200 to clear")],
     "respawn": [fx("Elites and bosses", "once per run")],                    # WarriorTrainingGroundPolicy.cs:62
     "words": ("warrior",)},
    {"key": "titans", "name": "Isles of the Titans", "kind": "instance", "maps": [41],
     "blurb": "End-game isle in three difficulties: Trial, Ordeal and Apotheosis.",
     "entry_kinds": [25, 26, 27], "gates": ["instance.titans_"], "rates": ["titans.", "instance.titans_entry"],
     "schedule": [fx("Open", "any time"), fx("Run length", "45 min"), fx("Fast clear", "30 min")],    # TitanIslesPolicy.cs:69-77
     "entry": [fx("Party", "1-5 players")],
     "monsters_from": "spawns",
     "monsters": [fx("Points to clear", "1,000")],
     "respawn": [fx("Respawn", "never")],
     "words": ("titan",)},
    {"key": "hemlock", "name": "Hemlock Island", "kind": "instance", "maps": [43],
     "blurb": "Level 120+ isle with its own boss rewards.",
     "entry_kinds": [28], "gates": ["instance.hemlock"], "rates": ["hemlock.", "instance.hemlock_entry"],
     "schedule": [fx("Open", "any time"), fx("Run length", "40 min")],                                  # HemlockIslePolicy.cs:60
     "entry": [fx("Level", "120-200")],
     "monsters_from": "spawns", "respawn": [fx("Respawn", "never")],
     "words": ("hemlock",)},
    {"key": "sanctum", "name": "Aether Sanctum", "kind": "instance", "maps": [70],
     "blurb": "Open end-game map with slow-returning bosses and elites.",
     "rates": ["sanctum."], "schedule": [fx("Open", "any time (open map)")],
     "entry": [fx("Level", "170-200")],                                          # AetherSanctumPolicy.cs:14-19
     "monsters_from": "spawns",
     "respawn": [fx("Bosses", "1 h"), fx("Elites", "15 min")],                 # MonsterRespawnPolicy.cs:73-76
     "words": ("sanctum",)},
    {"key": "pindus", "name": "Pindus battlefield", "kind": "battlefield", "maps": [38], "activity": "Pindus",
     "blurb": "Faction battlefield. Score by kills and by bringing down the Pindus Dragon.",
     "gates": ["battlefield.pindus"],
     "rates": ["battlefield.", "event.battlefield_minutes", "event.battlefield_shift_hours", "event.pindus_always_open"],
     "schedule": [fx("Opening times", "Wed 11:00, Sat 21:00, Sun 11:00 (the older times when 'IGG times' is off)"),  # BattlefieldSchedulePolicy.cs:139-155
                  fx("Round", "45 min unless the rate says otherwise")],
     "entry": [fx("Level", "60-200 (31-200 when the band rate is off)")],
     "monsters_from": "spawns",
     "monsters": [fx("Pindus Dragon", "1,000 points")],
     "respawn": [fx("Pindus Dragon", "5 min")],                                # MonsterRespawnPolicy.cs:53-55
     "edit": [("Opening times", "#/events", "Replace the opening times with your own windows.")],
     "words": ("pindus", "battlefield")},
    {"key": "nimini", "name": "Ni Mini Valley", "kind": "battlefield", "maps": [34], "activity": "NiMini",
     "blurb": "Faction battlefield for levels 50-89.",
     "gates": ["battlefield.nimini_"], "rates": ["battlefield.nimini_igg_times", "event.nimini_always_open", "event.battlefield_minutes"],
     "schedule": [fx("Opening times", "Fri 21:45, Sun 19:00 (IGG times) or Fri 19:00, Sat 07:00, Sun 19:00")],  # BattlefieldSchedulePolicy.cs:160-174
     "entry": [fx("Level", "50-89")],                                            # BattlefieldTransporterProtocol.cs:81-83
     "monsters_from": "spawns",
     "edit": [("Opening times", "#/events", "Replace the opening times with your own windows.")],
     "words": ("nimini", "ni mini")},
    {"key": "lelantine", "name": "Lelantine Farm", "kind": "battlefield", "maps": [42], "activity": "LelantineFarm",
     "blurb": "Saturday-night farm round: catch dogs with nets, kill elites and Cerberus for points.",
     "gates": ["battlefield.lelantine_farm"], "rates": ["event.lelantine_always_open", "instance.farm_points", "title.lelantine_pays_weekly"],
     "schedule": [fx("Window", "Sat 22:45-23:30")],                              # GateCatalog.cs:174
     "entry": [fx("Level", "31-200"), fx("Nets handed out", "40 at the start, then 5 more every minute")],  # LelantineFarmRoundPolicy.cs:82-85
     "monsters_from": "spawns",
     "monsters": [fx("Points", "normal 1, elite 10, Cerberus 1,000")],
     "respawn": [fx("Dogs", "60 s"), fx("Farm elites", "2 min"), fx("Cerberus", "45 min")],  # MonsterRespawnPolicy.cs:41-51
     "words": ("lelantine",)},
    {"key": "mycenae", "name": "Mycenae big bosses", "kind": "event", "maps": [6],
     "blurb": "Four big bosses in Mycenae. The transporter is open at set hours and costs Silver.",
     "gates": ["transport.mycenae"], "rates": [],
     "schedule": [fx("Transporter open", "daily 12:00-23:55")],                 # GateCatalog.cs:140
     "entry": [fx("Fee", "20,000 Silver")],                                      # GateCatalog.cs:87
     "monsters_from": "spawns",
     # Application/North/MycenaeBossPolicy.cs:24-29
     "monster_keys": ["A_elite_Ahrimanm_001", "A_elite_greecewarriorm_001", "A_elite_GuardCaptainm_001", "A_elite_FireDragonm_001"],
     "respawn": [fx("Each big boss", "a new random 30-60 min after every kill")],  # MycenaeBossPolicy.cs:17-18
     "words": ("mycenae",)},
    {"key": "spies", "name": "Spy invasion", "kind": "event", "maps": [0, 1],
     "blurb": "Enemy spies raid the capitals in waves.",
     "gates": ["event.spy_invasion"], "rates": ["event.spy_invasion"],
     "schedule": [fx("Windows", "Mon, Wed, Sat 19:00-19:30"), fx("Waves", "every 5 min")],  # GateCatalog.cs:261-263; SpyInvasionPolicy.cs:20
     "respawn": [fx("A killed spy", "returns with the next wave")],
     "monsters_from": "spawns",
     # Application/WorldInstances/SpyInvasionPolicy.cs:23-29
     "monster_keys": ["A_normals_greecewarrior_002", "A_normals_greecewarrior_004", "A_normals_greecewarrior_012",
                      "A_normalsA_greecewarrior_002", "A_normalsB_greecewarrior_002", "A_normals_greecewarrior_001",
                      "A_normals_greecewarrior_003", "A_normals_greecewarrior_008", "A_normalsA_greecewarrior_001",
                      "A_normalsB_greecewarrior_001"],
     "words": ("spy invasion",)},
    {"key": "treasure", "name": "Treasure Land", "kind": "event", "maps": [25],
     "blurb": "Sunday event map with capturable treasure monsters.",
     "gates": ["event.treasure_land"], "rates": ["pet.treasure_land_capture"],
     "schedule": [fx("Window", "Sun 22:00-23:00")],                              # GateCatalog.cs:249-252
     "entry": [fx("Level", "60-200")],
     "monsters_from": "spawns",
     "respawn": [fx("Bosses (while net capture is on)", "6 min")],               # TreasureLandCapturePolicy.cs:105
     "words": ("treasure land",)},
    {"key": "world_bosses", "name": "World bosses", "kind": "event", "maps": [], "monsters_from": "world_bosses",
     "blurb": "Field bosses that come back on a long timer and announce themselves.",
     "rates": ["world_boss.", "event.world_boss_notice"],
     "schedule": [fx("Open", "always: each boss returns on its own timer")],
     "respawn": [{"label": "Respawn", "value": "per boss: the published time, or the minutes on Server rates when set", "source": "rate"}],
     "words": ("world boss", "world_boss")},
    {"key": "troy", "name": "Trojan Expedition", "kind": "event", "maps": [44],
     "blurb": "Thursday-night boss chain with guild and personal rewards.",
     "rates": ["troy."],
     "schedule": [fx("Window", "Thu 20:00-21:00")],                              # Application/Troy/TroyEvent.cs:20
     "entry": [fx("Level", "50+")],
     "monsters_from": "spawns",
     "words": ("troy",)},
    {"key": "zeus", "name": "Zeus' Gift", "kind": "event", "maps": [],
     "blurb": "Weekly gift, praying stones and the weekend exchange.",
     "gates": ["event.zeus_gift_"], "rates": ["cap.zeus_", "event.zeus_stone_any_day"],
     "schedule": [fx("Exchange", "Sat 12:00 to Sun 23:55"), fx("Luck contest", "Sat 12:00 to Sun 12:00"),
                  fx("Claims", "Sun 12:00-23:55"), fx("Praying stones", "Mon-Fri")],   # ZeusGiftPolicy.cs:457-516
     "entry": [fx("Level", "55+")],
     "words": ("zeus",)},
    {"key": "seasons", "name": "Seasonal events", "kind": "event", "maps": [],
     "blurb": "Spring Festival, Easter, Halloween, Christmas and the rest: switched on with dates.",
     "rates": ["season."], "seasons": True,
     "edit": [("Switch seasons on and set dates", "#/events", "Each season has its own on/off and first and last day.")],
     "words": ("season",)},
    {"key": "exp_events", "name": "EXP events", "kind": "event", "maps": [], "exp_events": True,
     "blurb": "Double EXP weekends and other boosts with a start and an end.",
     "rates": ["event.weekend_exp_"],
     "edit": [("Start or end an EXP event", "#/world/events", "Give everyone (or a group) an EXP boost for a time.")],
     "words": ("exp event",)},
]
BY_KEY = {i["key"]: i for i in INSTANCES}
KIND_NAMES = {1: "Atlantis", 2: "Wonderland", 3: "Bay Under Attack", 10: "Trials of Hercules",
              21: "Warriors' ground 1", 22: "Warriors' ground 2", 23: "Warriors' ground 3", 24: "Warriors' ground 4",
              25: "Titans: Trial", 26: "Titans: Ordeal", 27: "Titans: Apotheosis", 28: "Hemlock Island"}
EXTRA_SETTINGS = {}     # instance key -> [{"key", "what", "value", "layer", "expose"}]: hand-added catalogue rows
_SETTINGS = None


def settings_hook():
    """B10 catalogue rows (data/instances-settings.json), loaded once."""
    global _SETTINGS
    if _SETTINGS is None:
        try:
            with open(SETTINGS_FILE, encoding="utf-8") as f:
                _SETTINGS = json.load(f).get("rows") or []
        except (OSError, ValueError):
            _SETTINGS = []
    return _SETTINGS


def catalogue_rows(inst, shown_rates=()):
    """the catalogue rows about one instance that the drawer does not already show as a rate."""
    words = tuple(w.lower() for w in inst.get("words") or ())
    out, seen = [], set(shown_rates)
    for r in list(settings_hook()) + list(EXTRA_SETTINGS.get(inst["key"], [])):
        text = ("%s %s" % (r.get("key") or "", r.get("what") or "")).lower()
        if not words or not any(w in text for w in words):
            continue
        if any(x in text for x in ("backup", "_bak", "retired", "migration")):     # housekeeping tables, not settings
            continue
        if not (r.get("what") or "").strip():
            continue
        k = (r.get("key") or "").split()[0] if r.get("key") else ""
        if k in seen:
            continue
        seen.add(k)
        out.append({"key": r.get("key"), "what": common.plain_note(r.get("what") or ""), "value": r.get("value"),
                    "layer": r.get("layer"), "applies": r.get("applies"), "expose": r.get("expose")})
    return out[:60]


# ----------------------------------------------------------------------------------------------- reads
def _has(ctx, table):
    return bool(W._v(ctx, "(SELECT to_regclass('public.%s') IS NOT NULL)" % table))


def _rows(ctx, table, sql):
    return W._q(ctx, sql) if _has(ctx, table) else []


def _rate_match(key, wanted):
    return any(key == w or (w.endswith((".", "_")) and key.startswith(w)) for w in wanted)


def snapshot(ctx):
    """everything the list needs, in a handful of reads."""
    d = {}
    d["rates"] = _rows(ctx, "server_rates", "(SELECT coalesce(json_agg(json_build_object('key', rate_key, 'value', value, "
                                            "'default', default_value, 'min', min_value, 'max', max_value, 'step', step, 'kind', kind, "
                                            "'unit', unit, 'label', label, 'description', description) ORDER BY sort_order, rate_key), '[]') "
                                            "FROM server_rates)")
    vexpr = W._ver_expr([("legacy_instance_settings", "instance_kind = s.instance_kind", "instance_kind")])
    d["legacy"] = _rows(ctx, "legacy_instance_settings", "(SELECT coalesce(json_agg(json_build_object('kind', s.instance_kind, "
                        "'free', s.free_entry_limit, 'paid', s.paid_retry_limit, 'version', %s) ORDER BY s.instance_kind), '[]') "
                        "FROM legacy_instance_settings s)" % vexpr)
    d["medusa"] = (W._q(ctx, "(SELECT to_jsonb(s) || jsonb_build_object('version', %s) FROM medusa_instance_settings s WHERE "
                             "instance_key = 'medusa')" % W._ver_expr([("medusa_instance_settings", "instance_key = 'medusa'",
                                                                       "instance_key")]))
                   if _has(ctx, "medusa_instance_settings") else None)
    d["gates"] = _rows(ctx, "level_band_overrides", "(SELECT coalesce(json_agg(to_jsonb(g) ORDER BY gate), '[]') FROM level_band_overrides g)")
    d["windows"] = _rows(ctx, "event_schedule_overrides", "(SELECT coalesce(json_agg(to_jsonb(e) ORDER BY activity, day_of_week, "
                                                          "start_minute), '[]') FROM event_schedule_overrides e)")
    d["tiers"] = _rows(ctx, "respawn_tier_overrides", "(SELECT coalesce(json_agg(to_jsonb(t) ORDER BY map_id, tier), '[]') FROM respawn_tier_overrides t)")
    d["seasons"] = _rows(ctx, "seasonal_events", "(SELECT coalesce(json_agg(to_jsonb(s) ORDER BY event_key), '[]') FROM seasonal_events s)")
    d["exp_events"] = W._v(ctx, "(SELECT count(DISTINCT source) FROM character_experience_modifiers WHERE kind = %d)" % W.EVENT_KIND) \
        if _has(ctx, "character_experience_modifiers") else 0
    d["world_bosses"] = world_bosses(ctx, d["rates"])
    cat = ctx.catalog.file("maps") or {}
    d["map_names"] = {int(k): (v or {}).get("name") for k, v in cat.items() if str(k).lstrip("-").isdigit() and (v or {}).get("name")}
    try:
        from . import _tier_overrides as T
        facts = T.map_facts(ctx)
        d["spawns"] = {int(s["map_id"]): s for s in facts.get("spawns") or [] if s.get("map_id") is not None}
    except Exception:            # noqa: BLE001 - the list still works without spawn counts
        d["spawns"] = {}
    return d


def world_bosses(ctx, rates):
    """[{map_id, key, seconds}] of the published world bosses; a world_boss.respawn_minutes_map_<id> rate above 0 wins
    (Game/WorldBossRespawn.cs:10-27)."""
    if not (_has(ctx, "gameplay_world_boss_definitions") and _has(ctx, "gameplay_content_publication")):
        return []
    rows = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('map_id', d.map_id, 'key', d.template_key, 'seconds', "
                     "d.respawn_interval_seconds) ORDER BY d.map_id), '[]') FROM gameplay_world_boss_definitions d JOIN "
                     "gameplay_content_publication p ON p.family = 'gameplay' AND p.revision = d.revision)")
    rv = {r["key"]: r["value"] for r in rates}
    for r in rows:
        m = rv.get("world_boss.respawn_minutes_map_%s" % r["map_id"])
        r["rate_minutes"] = float(m) if m not in (None, "") and float(m) > 0 else None
    return rows


DAYS = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"]


def _window_text(w):
    day = "closed" if int(w.get("day_of_week", 0)) < 0 else DAYS[int(w["day_of_week"]) % 7]
    if day == "closed":
        return "closed"
    s = int(w.get("start_minute") or 0)
    e = s + int(w.get("duration_minutes") or 0)
    return "%s %02d:%02d-%02d:%02d" % (day, s // 60, s % 60, (e // 60) % 24, e % 60)


def summary(inst, snap):
    """the list row + drawer header of one instance, with live values from the snapshot."""
    rates = [dict(r, description=common.plain_note(r.get("description") or "")) for r in snap["rates"]
             if _rate_match(r["key"], inst.get("rates") or [])]
    entries = []
    for row in snap["legacy"]:
        if row["kind"] in (inst.get("entry_kinds") or []):
            entries.append({"which": "legacy", "kind": row["kind"], "name": KIND_NAMES.get(row["kind"], "Kind %s" % row["kind"]),
                            "free": row["free"], "paid": row["paid"], "version": row["version"]})
    if inst.get("entry_medusa") and snap.get("medusa"):
        m = snap["medusa"]
        entries.append({"which": "medusa", "name": "Medusa Island", "free": m.get("daily_entry_limit"), "paid": 0,
                        "version": m.get("version")})
    gates = [g for g in snap["gates"] if any(g["gate"] == k or (k.endswith("_") and g["gate"].startswith(k)) for k in inst.get("gates") or [])]
    windows = [_window_text(w) for w in snap["windows"] if w.get("activity") == inst.get("activity")]
    tiers = [t for t in snap["tiers"] if int(t["map_id"]) in inst["maps"] or (int(t["map_id"]) == -1 and inst["maps"])]
    counts = {"normal": 0, "elite": 0, "boss": 0}
    for mid in ([] if inst.get("monster_keys") else inst["maps"]):
        s = snap["spawns"].get(mid) or {}
        for k in counts:
            counts[k] += int(s.get(k) or 0)
    # entry text for the table column
    if entries:
        e = entries[0]
        entry = ("%s free" % e["free"]) + ("" if e["which"] == "medusa" else ", %s" % ("unlimited paid" if e["paid"] is None else "%s paid" % e["paid"]))
        if len(entries) > 1:
            entry += " (each of %d)" % len(entries)
    else:
        entry = ""
    switch = next((r for r in rates if r["key"].endswith(("_entry", "_on", ".spy_invasion", "always_open"))), None)
    sched = windows or [f["value"] for f in inst.get("schedule") or [] if f["label"] not in ("Run length", "Round", "Fast clear")][:1]
    if inst.get("seasons"):
        on = [s["event_key"] for s in snap["seasons"] if s.get("enabled")]
        sched = ["%d of %d switched on" % (len(on), len(snap["seasons"]))] if snap["seasons"] else sched
    if inst.get("exp_events"):
        sched = ["%s running" % (snap.get("exp_events") or 0)]
    level = next((f["value"].split(" (")[0] for f in inst.get("entry") or [] if f["label"] in ("Level", "Lowest level")), "")
    if gates and gates[0].get("minimum_level") is not None:
        level = "%s-%s (Gates rule)" % (gates[0].get("minimum_level"), gates[0].get("maximum_level") or 200)
    src = inst.get("monsters_from")
    if src == "medusa":
        mtext = "fixed list; levels, HP and drops editable"
    elif src == "atlantis":
        mtext = "245 in 25 waves (fixed)"
    elif src == "wonderland":
        mtext = "8 islands (fixed)"
    elif src == "world_bosses":
        mtext = "%d bosses" % len(snap.get("world_bosses") or [])
    elif inst.get("monster_keys"):
        mtext = "%d types" % len(inst["monster_keys"])
    elif any(counts.values()):
        mtext = ", ".join("%d %s" % (counts[k], k) for k in ("normal", "elite", "boss") if counts[k])
    else:
        mtext = ""
    run = next((f["value"] for f in inst.get("schedule") or [] if f["label"] in ("Run length", "Round")), "")
    return {"key": inst["key"], "name": inst["name"], "kind": inst["kind"], "maps": inst["maps"], "blurb": inst.get("blurb"),
            "map_names": [snap["map_names"].get(m) or S.map_info(m)["name"] for m in inst["maps"]],
            "schedule": "; ".join(sched), "custom_windows": bool(windows), "run": run, "level": level, "entry": entry,
            "monsters_text": mtext, "entries": entries, "gates": gates, "tier_rows": tiers, "monster_counts": counts,
            "switch": switch, "rates": rates,
            "facts": {k: inst.get(k) or [] for k in ("schedule", "entry", "monsters", "rewards", "respawn")},
            "edit": [{"label": a, "href": b, "help": c} for a, b, c in inst.get("edit") or []]}


@hub.M.get("instances/list")
def instances_list(ctx):
    snap = snapshot(ctx)
    return {"instances": [summary(i, snap) for i in INSTANCES], "background": background(snap),
            "writable": bool(ctx.need_rb().writable)}


def background(snap):
    rates = [dict(r, description=common.plain_note(r.get("description") or "")) for r in snap["rates"] if r["key"] in BACKGROUND_RATES]
    return {"fixed": BACKGROUND, "rates": rates, "tier_rows": snap["tiers"]}


# ----------------------------------------------------------------------------------------------- monsters (drawer)
def _roster(name):
    try:
        with open(os.path.join(os.path.dirname(HERE), "data", name), encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def monsters(ctx, inst):
    """[{name, rank, level, hp, count, note}] for the drawer; read-only except Medusa (editable on its page)."""
    src = inst.get("monsters_from")
    out = []
    if src == "medusa" and _has(ctx, "medusa_monster_rules"):
        from . import _world_medusa as WM
        roster = WM._medusa_roster()
        for m in W._q(ctx, "(SELECT coalesce(json_agg(to_jsonb(m) ORDER BY m.template_alias, m.difficulty), '[]') FROM medusa_monster_rules m)"):
            r = roster.get(m["template_alias"]) or {}
            out.append({"name": r.get("name") or m["template_alias"], "rank": r.get("rank") or "", "difficulty": W.DIFFICULTY.get(int(m["difficulty"])),
                        "level": m.get("monster_level"), "hp": m.get("maximum_health"), "score": m.get("score"),
                        "corpse": m.get("corpse_without_loot_ms"), "corpse_loot": m.get("corpse_with_loot_ms")})
    elif src == "atlantis":
        d = _roster("atlantis-roster.json")
        base = d.get("rank_base_hp") or {}
        for r in d.get("roster") or []:
            out.append({"name": r.get("name"), "rank": r.get("rank"), "stage": r.get("stage"), "count": r.get("count"),
                        "hp": base.get(r.get("rank"))})
    elif src == "wonderland":
        d = _roster("wonderland-roster.json")
        side = (d.get("roster") or {}).get("athens") or []
        for r in side:
            if r.get("allied"):
                continue
            out.append({"name": r.get("name"), "rank": "boss" if r.get("boss") else "normal", "island": r.get("island"),
                        "level": r.get("level"), "hp": r.get("hp")})
    elif src == "world_bosses":
        for r in world_bosses(ctx, W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('key', rate_key, 'value', value)), '[]') "
                                             "FROM server_rates WHERE rate_key LIKE 'world_boss.%')") if _has(ctx, "server_rates") else []):
            mins = r["rate_minutes"] if r["rate_minutes"] else round(int(r["seconds"]) / 60)
            out.append({"name": ctx.catalog.name("monster", r["key"]) or r["key"], "rank": "boss", "map": W._map_name(ctx, int(r["map_id"])),
                        "map_id": r["map_id"], "respawn": "%s h" % round(mins / 60, 1) if mins >= 60 else "%s min" % mins,
                        "respawn_from": "rate" if r["rate_minutes"] else "published"})
    elif src == "spawns" and inst["maps"]:
        from . import _tier_overrides as T
        have = [sql for table, sql in T.SPAWN_SOURCES if _has(ctx, table)]
        if have:
            rows = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('map_id', map_id, 'key', k, 'n', n) ORDER BY map_id, n DESC), '[]') "
                             "FROM (SELECT s.map_id, s.k, count(*) n FROM (%s) s(map_id, k) WHERE s.map_id IN (%s)%s GROUP BY 1, 2) x)"
                        % (" UNION ALL ".join(have), ", ".join(str(int(m)) for m in inst["maps"]),
                           " AND s.k = ANY(%s::text[])" % common.lit("{" + ",".join(inst["monster_keys"]) + "}") if inst.get("monster_keys") else ""))
            for r in rows:
                k = r["key"] or ""
                out.append({"name": ctx.catalog.name("monster", k) or k, "rank": tier_of(k), "count": r["n"],
                            "map": W._map_name(ctx, int(r["map_id"])), "key": k})
    return out


def tier_of(key):
    """the server's respawn/drop tier: by the template key (Application/Npc/NpcContentOverrides.cs:114-117)."""
    k = (key or "").lower()
    return "boss" if "_boss" in k else "elite" if "_elite" in k else "normal"


@hub.M.get(r"instances/one/([a-z_]{1,32})")
def instances_one(ctx, key):
    inst = BY_KEY.get(key)
    if not inst:
        raise NotFound("No instance or event called %s." % key)
    snap = snapshot(ctx)
    s = summary(inst, snap)
    s["monsters"] = monsters(ctx, inst)
    s["catalogue"] = catalogue_rows(inst, [r["key"] for r in s["rates"]])
    s["background"] = background(snap)
    s["writable"] = bool(ctx.need_rb().writable)
    if inst.get("seasons"):
        s["seasons"] = snap["seasons"]
    if inst.get("key") == "medusa" and _has(ctx, "medusa_completion_reward_rules"):
        s["medusa_rewards"] = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('difficulty', difficulty, 'kind', reward_kind, "
                                        "'min', mn, 'max', mx, 'rows', n) ORDER BY difficulty, reward_kind), '[]') FROM (SELECT difficulty, "
                                        "reward_kind, min(honor_points) mn, max(honor_points) mx, count(*) n FROM medusa_completion_reward_rules "
                                        "GROUP BY 1, 2) x)")
    return s


# ----------------------------------------------------------------------------------------------- write: entries per day
@hub.M.post("instances/entries")
def instances_entries(ctx):
    """POST {which: 'legacy', instance_kind, free_entry_limit, paid_retry_limit|null, version}
    or {which: 'medusa', daily_entry_limit, version}. Any kind present in the table (World's route takes 1-3 only)."""
    b = ctx.body if isinstance(ctx.body, dict) else {}
    if b.get("which") == "medusa":
        n = W._int(b.get("daily_entry_limit"), 1, 99, "Medusa entries per day")
        parts = [("medusa_instance_settings", "instance_key = 'medusa'", "instance_key")]
        stmts = [W._ver_guard(parts, b.get("version"), "the Medusa entry limit"),
                 "UPDATE medusa_instance_settings SET daily_entry_limit = %d, updated_at = clock_timestamp() WHERE "
                 "instance_key = 'medusa'" % n]
        _CACHE.clear()
        return W._write(ctx, [common.scope(parts[0][0], parts[0][1])], "Medusa Island: %d entries per day" % n, stmts,
                        ["medusa_instance_settings.daily_entry_limit"], applies="now", advanced=True, target="instances")
    k = W._int(b.get("instance_kind"), 1, 255, "instance")
    if not W._v(ctx, "(SELECT EXISTS (SELECT 1 FROM legacy_instance_settings WHERE instance_kind = %d))" % k):
        raise Bad("This server has no entry row for instance %d." % k)
    free = W._int(b.get("free_entry_limit"), 0, 99, "free entries per day")
    paid = W._int(b.get("paid_retry_limit"), 0, 99, "paid retries", null=True)
    name = KIND_NAMES.get(k, "Instance %d" % k)
    parts = [("legacy_instance_settings", "instance_kind = %d" % k, "instance_kind")]
    stmts = [W._ver_guard(parts, b.get("version"), name + " entries"),
             "UPDATE legacy_instance_settings SET free_entry_limit = %d, paid_retry_limit = %s, updated_at = clock_timestamp() "
             "WHERE instance_kind = %d" % (free, "NULL" if paid is None else paid, k)]
    _CACHE.clear()
    return W._write(ctx, [common.scope(parts[0][0], parts[0][1])], "%s: %d free entries, %s paid retries" % (
        name, free, "unlimited" if paid is None else paid), stmts,
        ["legacy_instance_settings.free_entry_limit", "legacy_instance_settings.paid_retry_limit"], applies="now",
        advanced=True, target="instances")


# ----------------------------------------------------------------------------------------------- map layer
MAP_INDEX = {}
for _i in INSTANCES:
    for _m in _i["maps"]:
        MAP_INDEX.setdefault(_m, []).append(_i["key"])


_CACHE = {}             # database -> (time, compact list): the layer runs on every map view
CACHE_SECONDS = 10


def compact(ctx):
    db = getattr(ctx.need_rb(), "db", "")
    hit = _CACHE.get(db)
    if hit and time.time() - hit[0] < CACHE_SECONDS:
        return hit[1]
    snap = snapshot(ctx)
    rows = [{k: s[k] for k in ("key", "name", "kind", "maps", "map_names", "schedule", "run", "level", "entry", "monsters_text", "blurb")}
            for s in (summary(i, snap) for i in INSTANCES)]
    _CACHE[db] = (time.time(), rows)
    _CACHE["_wb"] = {int(r["map_id"]) for r in snap.get("world_bosses") or []}
    return rows


@hub.layer("instances")
def instances_layer(ctx, mid, base):
    """every instance/event (the hub table tab) and the ones that run on this map (badge + drawer)."""
    keys = list(MAP_INDEX.get(int(mid)) or [])
    rows = compact(ctx)
    if int(mid) in (_CACHE.get("_wb") or ()):
        keys.append("world_bosses")
    return {"here": keys, "all": rows}
