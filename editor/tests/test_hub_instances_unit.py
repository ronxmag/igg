"""Instances & events (B2) and Respawn tiers (B4): pure-logic checks, no database.
python3 -I -m unittest tests/test_hub_instances_unit.py (from editor/)."""
import json
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from modules import hub, respawn_tiers as RT, _hub_instances as HI  # noqa: E402

LEFTOVER_WORDS = (".cs", "Application/", "Game/", "_overrides", "server_rates", "legacy_instance")


def snap(**kw):
    base = {"rates": [{"key": "instance.atlantis_hardpoints", "value": 3, "label": "Atlantis honour", "description": "x"},
                      {"key": "drop.corpse_pages", "value": 1, "label": "Loot pages", "description": ""},
                      {"key": "event.pindus_always_open", "value": 0, "label": "Pindus always open", "description": ""}],
            "legacy": [{"kind": 1, "free": 3, "paid": 1, "version": "v1"}, {"kind": 25, "free": 1, "paid": None, "version": "v25"},
                       {"kind": 26, "free": 1, "paid": 0, "version": "v26"}],
            "medusa": {"daily_entry_limit": 1, "version": "vm"}, "gates": [], "windows": [], "tiers": [], "seasons": [],
            "exp_events": 0, "spawns": {}, "world_bosses": [], "map_names": {}}
    base.update(kw)
    return base


class Registry(unittest.TestCase):
    def test_keys_unique_and_complete(self):
        keys = [i["key"] for i in HI.INSTANCES]
        self.assertEqual(len(keys), len(set(keys)))
        for i in HI.INSTANCES:
            self.assertIn(i["kind"], ("instance", "battlefield", "event"))
            self.assertTrue(all(isinstance(m, int) and 0 <= m <= 255 for m in i["maps"]), i["key"])
            for sect in ("schedule", "entry", "monsters", "rewards", "respawn"):
                for f in i.get(sect) or []:
                    self.assertIn(f["source"], ("fixed", "rate", "table"), (i["key"], f))

    def test_every_entry_kind_named(self):
        for i in HI.INSTANCES:
            for k in i.get("entry_kinds") or []:
                self.assertIn(k, HI.KIND_NAMES)

    def test_user_text_has_no_file_or_table_names(self):
        for i in HI.INSTANCES:
            texts = [i["name"], i.get("blurb") or ""] + [f["label"] + " " + f["value"] + " " + (f.get("help") or "")
                                                          for s in ("schedule", "entry", "monsters", "rewards", "respawn") for f in i.get(s) or []]
            texts += [e[0] + " " + e[2] for e in i.get("edit") or []]
            for t in texts:
                for w in LEFTOVER_WORDS:
                    self.assertNotIn(w, t, (i["key"], t))
        for f in HI.BACKGROUND:
            self.assertNotIn(".cs", f["help"])

    def test_map_index(self):
        self.assertIn("medusa", HI.MAP_INDEX[204])
        self.assertIn("harbor", HI.MAP_INDEX[209])


class Summary(unittest.TestCase):
    def test_atlantis_entries_and_rates(self):
        s = HI.summary(HI.BY_KEY["atlantis"], snap())
        self.assertEqual(s["entry"], "3 free, 1 paid")
        self.assertEqual([r["key"] for r in s["rates"]], ["instance.atlantis_hardpoints"])
        self.assertEqual(s["schedule"], "any time")
        self.assertEqual(s["run"], "40 min")

    def test_titans_unlimited_and_each(self):
        s = HI.summary(HI.BY_KEY["titans"], snap())
        self.assertEqual(s["entry"], "1 free, unlimited paid (each of 2)")

    def test_medusa_entry(self):
        s = HI.summary(HI.BY_KEY["medusa"], snap())
        self.assertEqual(s["entries"][0]["which"], "medusa")
        self.assertEqual(s["entry"], "1 free")

    def test_custom_windows_replace_compiled(self):
        s = HI.summary(HI.BY_KEY["pindus"], snap(windows=[{"activity": "Pindus", "day_of_week": 3, "start_minute": 1260, "duration_minutes": 45}]))
        self.assertTrue(s["custom_windows"])
        self.assertEqual(s["schedule"], "Wed 21:00-21:45")

    def test_gate_rule_wins_level(self):
        s = HI.summary(HI.BY_KEY["medusa"], snap(gates=[{"gate": "instance.medusa", "minimum_level": 100, "maximum_level": 200}]))
        self.assertEqual(s["level"], "100-200 (Gates rule)")

    def test_tier_rows_for_instance_maps(self):
        rows = [{"map_id": 38, "tier": "elite", "minimum_seconds": 60, "maximum_seconds": 90}, {"map_id": 22, "tier": "elite"}]
        s = HI.summary(HI.BY_KEY["pindus"], snap(tiers=rows))
        self.assertEqual([r["map_id"] for r in s["tier_rows"]], [38])

    def test_window_text(self):
        self.assertEqual(HI._window_text({"day_of_week": -1}), "closed")
        self.assertEqual(HI._window_text({"day_of_week": 6, "start_minute": 22 * 60 + 45, "duration_minutes": 45}), "Sat 22:45-23:30")


class Hook(unittest.TestCase):
    def test_settings_file_loads(self):
        rows = HI.settings_hook()
        self.assertTrue(rows, "data/instances-settings.json is empty or missing")
        self.assertTrue(all("key" in r for r in rows))

    def test_catalogue_rows_skip_shown_rates_and_housekeeping(self):
        HI.EXTRA_SETTINGS["medusa"] = [{"key": "medusa.test_hook", "what": "Medusa hook test", "value": 1, "layer": "C# constant"},
                                       {"key": "medusa_backup_1", "what": "Medusa backup table"}]
        try:
            rows = HI.catalogue_rows(HI.BY_KEY["medusa"], ["instance.medusa_honor"])
            keys = [r["key"] for r in rows]
            self.assertIn("medusa.test_hook", keys)
            self.assertNotIn("medusa_backup_1", keys)
            self.assertNotIn("instance.medusa_honor", keys)
        finally:
            HI.EXTRA_SETTINGS.pop("medusa", None)


class Layer(unittest.TestCase):
    def test_layer_registered_and_marks_maps(self):
        self.assertIn("instances", hub.LAYERS)
        old = HI.compact
        HI.compact = lambda ctx: [{"key": "medusa"}]
        try:
            v = HI.instances_layer(None, 204, {})
            self.assertEqual(v["here"], ["medusa"])
            self.assertEqual(HI.instances_layer(None, 99, {})["here"], [])
        finally:
            HI.compact = old


class RespawnTiers(unittest.TestCase):
    def test_tier_by_key(self):
        self.assertEqual(RT.tier_of("B_bossA_dragon_002"), "boss")
        self.assertEqual(RT.tier_of("B_eliteB_stymphalianbird_001"), "elite")
        self.assertEqual(RT.tier_of("A_normal_wolf_001"), "normal")
        self.assertEqual(RT.tier_of("A_bossE_lion_002"), "boss")

    def test_own_timers(self):
        self.assertEqual(RT.own_timer(8, "B_eliteB_stymphalianbird_001", "elite")[0], "1 h")
        self.assertEqual(RT.own_timer(42, "A_normalA_male_001", "normal")[0], "60 s")
        self.assertEqual(RT.own_timer(210, "anything_elite", "elite")[0], "once per run")
        self.assertIsNone(RT.own_timer(210, "A_normal_x", "normal"))
        self.assertEqual(RT.own_timer(2, "A_normal_female_001", "normal")[0], "5 min")
        self.assertEqual(RT.own_timer(0, "A_normals_greecewarrior_002", "normal")[0], "next wave")
        self.assertIsNone(RT.own_timer(22, "C_normal_deer_005", "normal"))
        self.assertEqual(RT.own_timer(22, "C_boss_dragon_002", "boss")[0], "own")

    def test_facts(self):
        old = RT.W._v
        RT.W._v = lambda ctx, expr: 1
        try:
            f = RT.facts(None)
        finally:
            RT.W._v = old
        self.assertIn("210", f["never_maps"])
        self.assertEqual((f["corpse"], f["corpse_loot"], f["default"], f["min_rule"]), (5, 20, 10, 15))
        self.assertIn("Respawn tier rule", [o[0] for o in f["order"]])
        json.dumps(f)

    def test_default_text_is_ten_seconds(self):
        from modules import _tier_overrides as T
        self.assertIn("10 seconds", T.DEFAULTS["respawn"])


if __name__ == "__main__":
    unittest.main()
