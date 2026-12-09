#!/usr/bin/env python3
"""Unit test (no database): B5 monster stats and the hub Progression part.
  * the EXP table is the server's own (parsed from server/src/.../MonsterRewardCatalog.cs when the repo has it);
  * kill rewards: rank step (elite x5, boss 20/30/40 by level, pets x1, switch off = x1), global basis points, rates
    truncated and capped (MonsterRewardPolicySnapshot / ServerRates.Multiply);
  * map order and previous / next map; per-rank medians; the hub's per-type rows;
  * the B10 'applies' snapshot maps to known chip kinds.
    python3 -I tests/test_monster_stats_unit.py"""
import os, re, sys, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
from modules import _monster_stats as MS, _b10_applies as B10  # noqa: E402

CS = os.path.join(os.path.dirname(os.path.dirname(HERE)), "server", "src", "Godswar.Server", "Game", "MonsterRewardCatalog.cs")
RATES = {"exp.monster": 15.0, "tp.monster": 10.0, "pet.exp_monster": 10.0, "monster.exp_rank_multiplier": 1.0}


class Rewards(unittest.TestCase):
    @unittest.skipUnless(os.path.exists(CS), "server source not in this checkout")
    def test_exp_table_matches_the_server(self):
        src = open(CS, encoding="utf-8").read()
        arr = re.search(r"MonsterExperience =\s*\[(.*?)\];", src, re.S).group(1)
        self.assertEqual([int(x) for x in re.findall(r"\d+", arr)], MS.EXP_TABLE)
        self.assertIn("CapturedNormalMonsterMultiplier = %d" % MS.CAPTURED_MULTIPLIER, src)
        self.assertIn("NormalTalentExperience = %d" % MS.TALENT_PER_KILL, src)

    def test_stock_and_rates(self):
        r = MS.kill_reward(49, "normal", False, RATES)
        self.assertEqual((r["stock"], r["exp"], r["talent"], r["pet"]), (292, 292 * 15, 100, 2920))   # Poisonous Spider Lv49

    def test_rank_steps(self):
        self.assertEqual(MS.kill_reward(60, "elite", False, RATES)["step"], 5)
        self.assertEqual([MS.kill_reward(lv, "boss", False, RATES)["step"] for lv in (99, 100, 139, 140, 200)], [20, 30, 30, 40, 40])
        self.assertEqual(MS.kill_reward(60, "boss", True, RATES)["step"], 1)                          # pets never step
        off = dict(RATES, **{"monster.exp_rank_multiplier": 0})
        self.assertEqual(MS.kill_reward(150, "boss", False, off)["step"], 1)
        # pet EXP never takes the rank step
        self.assertEqual(MS.kill_reward(150, "boss", False, RATES)["pet"], MS.base_exp(150) * 10)

    def test_tier_clamp_and_global(self):
        self.assertEqual(MS.base_exp(0), MS.base_exp(1))
        self.assertEqual(MS.base_exp(500), MS.base_exp(200))
        self.assertEqual(MS.kill_reward(1, "normal", False, {"exp.monster": 1}, global_bp=25000)["exp"], 80 * 25000 // 10000)
        self.assertEqual(MS._rate(7, "1.5"), 10)                     # truncated
        self.assertEqual(MS.kill_reward(200, "boss", False, {"exp.monster": 1000000})["exp"], MS.MAX_AWARD)


class Order(unittest.TestCase):
    MAPS = [{"id": 0, "section": "regular", "town": True, "level_median": 7}, {"id": 3, "section": "regular", "town": False, "level_median": 54},
            {"id": 2, "section": "regular", "town": False, "level_median": 24}, {"id": 5, "section": "regular", "town": False, "level_median": 58},
            {"id": 205, "section": "instance", "town": False, "level_median": 150}, {"id": 208, "section": "instance", "town": False, "level_median": 58}]

    def test_sort_and_neighbours(self):
        ms = MS.sort_maps([dict(m) for m in self.MAPS])
        self.assertEqual([m["id"] for m in ms], [0, 2, 3, 5, 208, 205])
        p, n = MS.neighbours(ms, 3)
        self.assertEqual((p["id"], n["id"]), (2, 5))
        p, n = MS.neighbours(ms, 2)
        self.assertEqual((p, n["id"]), (None, 3))                  # the town is not a step of the progression
        p, n = MS.neighbours(ms, 5)
        self.assertEqual((p["id"], n), (3, None))                  # the next section is not "next"
        self.assertEqual(MS.neighbours(ms, 99), (None, None))

    def test_rank_summary_and_hub_types(self):
        from modules import _hub_progression as HP
        rows = [dict(template="a", name="A", rank="normal", pet=False, level=10, count=5, hp=100, exp=1),
                dict(template="a", name="A", rank="normal", pet=False, level=11, count=2, hp=110, exp=1),
                dict(template="b", name="B", rank="normal", pet=False, level=12, count=1, hp=300, exp=1),
                dict(template="p", name="P", rank="normal", pet=True, level=1, count=9, hp=10, exp=1)]
        s = MS.rank_summary(rows)
        self.assertEqual((s["normal"]["types"], s["normal"]["hp"]), (2, 110))   # pets left out
        t = {x["template"]: x for x in HP.types_of(rows)}
        self.assertEqual((t["a"]["level"], t["a"]["level_min"], t["a"]["level_max"], t["a"]["count"], t["a"]["hp"]), (10, 10, 11, 7, 100))


class Applies(unittest.TestCase):
    def test_every_row_has_a_chip(self):
        for k, v in B10.all_rows().items():
            self.assertIn(v["chip"], ("hot_reload", "after_restart", "never", "now"), k)
        self.assertEqual(B10.info("gm_monster_attributes")["applies"], "Live")
        self.assertEqual(B10.info("level_band_overrides")["chip"], "hot_reload")


if __name__ == "__main__":
    unittest.main()
