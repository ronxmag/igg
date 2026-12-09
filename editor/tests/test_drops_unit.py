"""Drop browser (editor overhaul, Phase 2): the code-only drops listed in modules/drops.py match the game server's
source in this repo (item ids, monster lists, rate keys). Run: python3 tests/test_drops_unit.py"""
import os
import re
import sys
import unittest

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
from modules import drops as DR  # noqa: E402

SRC = os.path.join(HERE, "..", "server", "src", "Godswar.Server")


def cs(*parts):
    p = os.path.join(SRC, *parts)
    if not os.path.exists(p):
        raise unittest.SkipTest("server source not here: " + p)
    return open(p, encoding="utf-8").read()


class Specials(unittest.TestCase):
    def test_magic_bell_templates(self):
        src = cs("Application", "World", "Content", "MagicBellLootRule.cs")
        block = src[src.index("Templates ="):src.index("ToFrozenSet")]
        self.assertEqual(sorted(re.findall(r'"([A-Za-z0-9_]+)"', block)), sorted(DR.MAGIC_BELL_TEMPLATES))
        self.assertIn("ItemId = 4113", src)

    def test_skill_book_chests(self):
        src = cs("Application", "World", "Content", "SkillBookChestLootRule.cs")
        got = {k: [int(m), int(c)] for k, m, c in re.findall(r'\["([A-Za-z0-9_]+)"\] = \((\d+), (\d+)\)', src)}
        self.assertEqual(got, DR.CHESTS)

    def test_item_ids_and_rate_keys(self):
        rules = {"golden_gem": "GoldenGemLootRule.cs", "god_gems": "GodGemLootRule.cs", "sanctum_gems": "SanctumGemLootRule.cs"}
        for key, f in rules.items():
            src = cs("Application", "World", "Content", f)
            s = next(x for x in DR.SPECIALS if x["key"] == key)
            for item in s["items"]:
                self.assertIn(str(item), src, "%s item %s" % (key, item))
        every = ""
        for root, _, files in os.walk(SRC):
            for f in files:
                if f.endswith(".cs"):
                    every += open(os.path.join(root, f), encoding="utf-8").read()
        for s in DR.SPECIALS:
            for k, v in s.items():
                if k.endswith("_rate"):
                    self.assertIn('"%s"' % v, every, "rate key %s is not in the server" % v)

    def test_christmas_deer_and_seasons(self):
        src = cs("Application", "Seasons", "ChristmasRules.cs")
        for m, k in DR.CHRISTMAS_DEER:
            self.assertIn('(%d, "%s")' % (m, k), src)
        self.assertIn("Antler = 4005", src)
        src = cs("Application", "Seasons", "SeasonalEvents.cs")
        self.assertIn("mapId is not (11 or 13)", src)
        for item in (3945, 3946, 3947, 3948):
            self.assertIn(str(item), src)

    def test_season_items_and_rates(self):
        for s in DR.SPECIALS:
            if not s.get("season") or s["key"] in ("thanksgiving", "christmas"):
                continue
            src = cs("Application", "Seasons", s["source"])
            items = [3800, 3805, 3920] if s["key"] == "mid_autumn" else s["items"]   # 3800-3805 is a range in the source
            for item in items:
                self.assertRegex(src, r"\b%d\b" % item, "%s item %s" % (s["key"], item))
            for k in [s.get("chance_rate")] + list(s.get("rates") or []):
                if k:
                    self.assertTrue('"%s"' % k in src or k.split(".")[1] in src, "%s rate %s" % (s["key"], k))

    def test_help_text_has_no_decision_ids(self):
        for s in DR.SPECIALS:
            self.assertNotRegex(s["text"] + s["name"], r"\b[dF]-?\d{2,3}\b|the admin")


if __name__ == "__main__":
    unittest.main()
