"""Build lab (modules/maxlab.py) and the talent level gate of the Character maxer (request E, 8 Dec 2026). Pure tests, no
database: the gate (TalentProgression.CalculateRequiredPlayerLevel via skills.talent_required_level), the maxer clamping
its talent rank to the plan's level, the build data file, and the stat key mapping of the two character sources."""
import json
import os
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
sys.path.insert(0, HERE)
from modules import common, maxer as MX, maxlab as ML, skills as SK  # noqa: E402
import test_maxer_rewards_unit as T  # noqa: E402


class TalentGate(unittest.TestCase):
    def test_rank_for_level(self):
        for level, rank in [(1, 1), (119, 39), (120, 40), (139, 59), (140, 60), (141, 63), (159, 99), (160, 100), (200, 100)]:
            self.assertEqual(MX.talent_rank_for_level(level), rank, level)

    def test_gate_matches_the_required_level(self):
        for level in range(1, 201):
            r = MX.talent_rank_for_level(level)
            if r:
                self.assertLessEqual(SK.talent_required_level(r - 1), level)
            if r < SK.TALENT_RANK_CAP:
                self.assertGreater(SK.talent_required_level(r), level)

    def _plan(self, level, rank, cur_level=None):
        talents = [{"id": 1, "class": 0, "prefix": 0, "prefix_rank": 0, "name": "Healthy"}]
        d = T.char(prof=0, level=cur_level or level)
        return MX.build_plan(d, dict(T.OPTS, quests=False, level=level, talent_rank=rank), {}, talents, T.RULES, {}, T.meta_of, T.rw())

    def test_maxer_cuts_the_rank_to_the_level(self):
        p = self._plan(130, 60)
        ranks = {int(r["talent_id"]): int(r["rank"]) for r in p["after"]["character_talents"]}
        self.assertEqual(ranks, {1: 50})
        self.assertTrue(any("rank 50, not 60" in w and "level 140" in w for w in p["warnings"]), p["warnings"])
        self.assertTrue(all("rank 60" not in s or "INSERT" not in s for s in p["sql"]))

    def test_maxer_keeps_an_allowed_rank(self):
        p = self._plan(140, 60)
        self.assertEqual([int(r["rank"]) for r in p["after"]["character_talents"]], [60])
        self.assertFalse(any("not 60" in w for w in p["warnings"]))
        p = self._plan(160, 100)
        self.assertEqual([int(r["rank"]) for r in p["after"]["character_talents"]], [100])

    def test_the_raised_level_counts(self):
        # the level the plan reaches (here 150 from a level-100 character) decides, not the level now
        p = self._plan(150, 100, cur_level=100)
        self.assertEqual([int(r["rank"]) for r in p["after"]["character_talents"]], [MX.talent_rank_for_level(150)])

    def test_route_gate_table(self):
        g = ML.talent_gate()
        self.assertEqual(len(g), 100)
        self.assertEqual(dict(g)[60], 140)
        self.assertEqual(dict(g)[100], 160)


class Data(unittest.TestCase):
    D = ML.load_data()

    def test_builds(self):
        self.assertEqual(len(self.D["builds"]), 38)
        for b in self.D["builds"]:
            for k in ("max_hp", "max_mp", "phys_attack", "hit", "dodge", "crit", "crit_res", "attack_interval_ms"):
                self.assertIn(k, b["stats"], b["id"])
            self.assertLessEqual(b["talents"]["level_gate"], b["level"])
            self.assertEqual(b["regen"]["mp"], self.D["regen"]["mp"][b["level"] - 1][b["profession"]] + b["stats"]["mp_recovery"])

    def test_source_is_stamped(self):
        self.assertTrue(self.D["source"]["maxer_sim_commit"])
        self.assertNotEqual(self.D["source"]["maxer_sim_commit"], "unknown")

    def test_pets_and_dead_skills(self):
        by = {f["family"]: f for f in self.D["pets"]}
        self.assertTrue(by["Vampiric"]["works"])
        self.assertEqual(by["Vampiric"]["key"], "life_absorb_bp")
        for dead in ("Force Shield", "Guard", "Sacrifice", "Agility", "Luck"):
            self.assertFalse(by[dead]["works"], dead)
            self.assertTrue(by[dead]["why"])

    def test_regen_table(self):
        self.assertEqual(len(self.D["regen"]["hp"]), 200)
        self.assertEqual(self.D["regen"]["mp"][199], [298, 372, 397, 496])   # level 200 (tools/maxer-sim REGEN_L200)

    def test_skills_have_rotation_fields(self):
        for cls in ("Warrior", "Champion", "Priest", "Mage"):
            for s in self.D["skills"][cls]:
                for k in ("mp", "cooldown_ms", "cast_ms", "stiff_ms", "gcd_ms", "power", "flat", "kind"):
                    self.assertIn(k, s)

    def test_no_code_names_in_page_text(self):
        # house style: the pet and skill text shown on the page has no file, class or setting names
        texts = [f["why"] or "" for f in self.D["pets"]] + [f["suits"] for f in self.D["pets"]] + \
                [s["effect"] for v in self.D["skills"].values() for s in v]
        for t in texts:
            self.assertNotRegex(t, r"\.cs\b|@|UNSURE|TrainingDummy|combat\.", t)

    def test_editor_does_not_read_tools(self):
        self.assertEqual(os.path.basename(os.path.dirname(ML.DATA)), "data")
        src = open(os.path.join(HERE, "..", "modules", "maxlab.py"), encoding="utf-8").read()
        self.assertNotIn('"tools"', src)


class Mapping(unittest.TestCase):
    def test_server_keys(self):
        s = ML.from_server({"maxHp": 100, "physicalAttack": 5, "ignorePhysicalDefense": 9000, "criticalDamageReduction": 10,
                            "basicAttackIntervalMilliseconds": 2300, "name": "x", "weaponScore": 7})
        self.assertEqual(s, {"max_hp": 100, "phys_attack": 5, "ignore_phys_def_bp": 9000, "crit_damage_reduction_bp": 10,
                             "attack_interval_ms": 2300})

    def test_summary_estimate(self):
        s = ML.from_summary({"max_hp": 10, "physical_attack": 3, "damage_absorb": 400, "critical": 7}, 1)
        self.assertEqual((s["max_hp"], s["phys_attack"], s["crit"]), (10, 3, 7))
        self.assertEqual((s["phys_flat_absorb"], s["magic_flat_absorb"]), (400, 400))
        self.assertEqual(s["attack_interval_ms"], 2300)

    def test_only_read_routes(self):
        # the lab writes nothing itself: Max goes through the Character maxer's routes (already open to GMs)
        m = common.REGISTRY["maxlab"]
        routes = getattr(m, "routes", None) or getattr(m, "_routes", None)
        if routes is None:
            self.skipTest("route table not exposed")
        methods = {r[0] if isinstance(r, tuple) else getattr(r, "method", "GET") for r in routes}
        self.assertEqual(methods, {"GET"})


if __name__ == "__main__":
    unittest.main()
