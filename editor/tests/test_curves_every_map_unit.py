"""Monster stats & curve (monster workbench step 2): the curve maths is the game server's, every map has a curve, and the
server's rules hold (explicit values, pets and passive attack never scale; code-built maps only take HP and attack).

The full editor-vs-server comparison on real data is tests/test_monster_workbench_parity_rig.py (rig only)."""
import sys
import unittest
from decimal import Decimal
from pathlib import Path
from types import SimpleNamespace
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from modules import curves as C, _monster_curve_math as CM
from modules.common import Bad


class Maths(unittest.TestCase):
    def test_at_is_linear_flat_outside_and_rounds_like_csharp(self):
        pts = [[140, 100], [200, 300]]
        self.assertEqual(Decimal(100), CM.at(pts, 1))
        self.assertEqual(Decimal(200), CM.at(pts, 170))
        self.assertEqual(Decimal(300), CM.at(pts, 255))
        self.assertEqual(Decimal("100.3333"), CM.at([[1, 100], [4, 101]], 2))        # 4 decimals
        self.assertEqual(Decimal("100.6667"), CM.at([[1, 100], [4, 101]], 3))
        self.assertEqual(Decimal(150), CM.at([[60, 150]], 200), "one point = flat")

    def test_scale_rounds_away_from_zero_and_never_below_one(self):
        self.assertEqual(3, CM.scale(2, Decimal(125)))         # 2.5 -> 3
        self.assertEqual(1, CM.scale(1, Decimal(10)))          # 0.1 -> at least 1
        self.assertEqual(0, CM.scale(0, Decimal(300)))         # a miss stays a miss
        self.assertEqual(7, CM.scale(7, Decimal(100)))
        self.assertEqual(CM.UINT_MAX, CM.scale(CM.UINT_MAX - 3, Decimal(500), CM.UINT_MAX))

    def test_a_group_curve_replaces_all_for_that_group(self):
        curves = {("all", "hp"): [[1, 200]], ("boss", "hp"): [[1, 300]]}
        self.assertEqual(Decimal(300), CM.percent(curves, "boss", "hp", 150))
        self.assertEqual(Decimal(200), CM.percent(curves, "elite", "hp", 150))
        self.assertEqual(Decimal(100), CM.percent(curves, "boss", "attack", 150))

    def test_explicit_values_pets_passive_and_code_built_maps_never_scale(self):
        prof = dict(CM.formula(150), level=150)
        curves = {("all", "attack"): [[1, 200]], ("all", "defence"): [[1, 50]]}
        out = CM.curved_profile(31, "A_normal_testmob_001", prof, {"physical_defense"}, curves, False, False, False)
        self.assertEqual(prof["physical_attack"] * 2, out["physical_attack"])
        self.assertEqual(prof["physical_defense"], out["physical_defense"], "explicit defence untouched")
        self.assertEqual(CM.scale(prof["magic_defense"], 50), out["magic_defense"])
        self.assertEqual(prof, CM.curved_profile(31, "x", prof, set(), curves, False, False, True), "pets")
        self.assertEqual(prof, CM.curved_profile(205, "x", prof, set(), curves, False, False, False), "Atlantis: at the hit")
        passive = CM.curved_profile(31, "A_normals_greecewarrior_001", dict(prof, physical_attack=1, magic_attack=1), set(), curves, False, False, False)
        self.assertEqual(1, passive["physical_attack"], "passive monsters hit for 1")
        sug = CM.curved_profile(31, "x", prof, set(), curves, False, False, False, suggested=True)
        self.assertEqual(prof["physical_attack"], sug["physical_attack"], "the suggested attack is not scaled")

    def test_spawn_hp(self):
        curves = {("all", "hp"): [[1, 150]]}
        self.assertEqual(15000, CM.spawn_health(31, 10000, 120, False, False, False, False, curves))
        self.assertEqual(10000, CM.spawn_health(31, 10000, 120, False, False, False, True, curves), "explicit HP edit")
        self.assertEqual(10000, CM.spawn_health(204, 10000, 120, False, False, False, False, curves), "Medusa HP is the rule's")
        self.assertEqual(10000, CM.spawn_health(31, 10000, 120, False, False, True, False, curves), "pets")

    def test_points_are_checked_like_the_table(self):
        for bad in ([], [[0, 100]], [[1, 600]], [[1, 5]], [[10, 100], [10, 120]], [[1, 100]] * 17, [["a", 1]]):
            with self.assertRaises(CM.CurveError):
                CM.clean_points(bad)
        self.assertEqual([[1, Decimal("100.00")], [200, Decimal("150.00")]], CM.clean_points([[200, 150], [1, 100]]))


class EveryMap(unittest.TestCase):
    def test_kinds_and_what_each_map_takes(self):
        self.assertEqual("atlantis", C.kind_of(205))
        self.assertEqual("wonderland", C.kind_of(207))
        self.assertEqual("medusa", C.kind_of(200))
        self.assertEqual("medusa", C.kind_of(204))
        self.assertEqual("spawns", C.kind_of(208))
        with self.assertRaises(Bad):
            C._clean_curves(205, {"all": {"defence": [[1, 120]]}})      # fixed in the server code there
        with self.assertRaises(Bad):
            C._clean_curves(31, {"island3": {"hp": [[1, 120]]}})        # islands only on Wonderland
        with self.assertRaises(Bad):
            C._clean_curves(31, {"all": {"hp": [[1, 900]]}})            # the server's bounds
        ok = C._clean_curves(207, {"island3": {"hp": [[1, 120]], "attack": None}})
        self.assertEqual([("island3", "hp")], list(ok))

    def test_retired_routes_refuse(self):
        ctx = SimpleNamespace(body={})
        with self.assertRaises(Bad):
            C.apply_retired(ctx)
        with self.assertRaises(Bad):
            C.sliders_retired(ctx)

    def test_atlantis_hp_is_the_server_balance(self):
        self.assertEqual(4166666, CM.atlantis_hp(500000, 150, 5, 1))
        self.assertEqual(15000, CM.atlantis_hp(15000, 90, 1, 1))


if __name__ == "__main__":
    unittest.main()
