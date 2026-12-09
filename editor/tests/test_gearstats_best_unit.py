"""25 Nov (the admin): "best gear must follow the selected character's class: magic stats for Priests and Mages". The Gear
stats page's "Quick: best 4" used to take the first four legal stats for every class. No database needed."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from modules import gearstats as G  # noqa: E402
from modules import mount_gear as MG  # noqa: E402


def opts(kind):
    return [{"key": G._N[n]} for n in G.GUIDE[kind]]


class Best(unittest.TestCase):
    def test_sets(self):
        self.assertEqual([G.stat_set(p) for p in range(4)], ["physical", "physical", "magic", "magic"])

    def test_never_the_other_sides_attack(self):
        for kind in G.GUIDE:
            for prof in range(4):
                best = G.best_keys(opts(kind), prof)
                self.assertLessEqual(len(best), G.MAX_STATS)
                bad = {"matk", "mdmg"} if prof < 2 else {"patk", "pdmg"}
                self.assertFalse(bad & set(best), (kind, prof, best))

    def test_ring_and_gloves(self):
        self.assertEqual(G.best_keys(opts("Ring"), 0), ["patk", "pdmg", "crit", "hitbuff"])
        self.assertEqual(G.best_keys(opts("Ring"), 3), ["matk", "mdmg", "crit", "hitbuff"])
        self.assertEqual(G.best_keys(opts("Gloves"), 2), ["matk", "mdmg", "crit", "hit"])

    def test_every_order_names_every_family(self):
        for order in G.BEST_ORDER.values():
            self.assertEqual(sorted(set(order) | {"patk", "pdmg", "matk", "mdmg"}), sorted(G.FAMILIES))

    def test_mount_adder_matches(self):
        for prof in range(4):
            self.assertEqual(MG.CLASS_STATS[prof][0][0], "m" if G.stat_set(prof) == "magic" else "p")


if __name__ == "__main__":
    unittest.main()
