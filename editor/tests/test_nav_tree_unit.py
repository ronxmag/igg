"""Sidebar tree (editor overhaul, Phase 1): every page shown exactly once, every placement and sub-page link real.
Run: python3 tests/test_nav_tree_unit.py"""
import importlib
import os
import re
import sys
import unittest

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
from modules import common as C  # noqa: E402

for f in sorted(os.listdir(os.path.join(HERE, "modules"))):
    if f.endswith(".py") and not f.startswith("_") and f != "common.py":
        importlib.import_module("modules." + f[:-3])


def tree():
    return C.nav_tree(sorted(C.REGISTRY.values(), key=lambda m: (m.order, m.name)))


class NavTree(unittest.TestCase):
    def test_every_module_once(self):
        names = [n for g in tree() for i in g["items"] if i["kind"] in ("module", "tabs")
                 for n in (i["modules"] if i["kind"] == "tabs" else [i["name"]])]
        want = sorted(n for n, m in C.REGISTRY.items() if m.group != "library")
        self.assertEqual(sorted(names), want)

    def test_nothing_left_in_other(self):
        self.assertNotIn("other", [g["key"] for g in tree()], "place every page in NAV_PLACE")

    def test_placements_are_real_modules(self):
        for name, (g, _) in C.NAV_PLACE.items():
            self.assertIn(g, C.NAV_GROUP_KEYS)
            if name != "staged":          # the Staged changes page registers itself; listed before it exists is fine
                self.assertIn(name, C.REGISTRY, name)

    def test_world_section_links_exist(self):
        js = open(os.path.join(HERE, "static", "modules", "world.js"), encoding="utf-8").read()
        sections = set(re.findall(r'^\s*\["([a-z]+)", "', js[js.index("const SECTIONS"):js.index("];", js.index("const SECTIONS"))], re.M))
        for g, pos, key, title, href, help_ in C.NAV_LINKS:
            self.assertEqual(href, "#/" + key)
            if key.startswith("world/"):
                self.assertIn(key.split("/")[1], sections, key)
            else:
                self.assertIn(key, ("library",))

    def test_monsters_group_folds_monster_pages(self):
        g = {x["key"]: x for x in tree()}["monsters"]
        keys = [i.get("name") or i.get("key") for i in g["items"] if i["kind"] != "heading"]
        for k in ("monsters", "curves", "world/gm", "respawn_tiers", "world/bosses", "world/medusa"):
            self.assertIn(k, keys)

    def test_tab_groups_are_real_and_in_one_group(self):
        for key, title, members, help_ in C.NAV_TABS:
            self.assertTrue(set(members) <= set(C.REGISTRY), members)
            self.assertEqual(len({C.nav_group_of(C.REGISTRY[m]) for m in members}), 1, key)

    def test_redirects_point_somewhere(self):
        for old, new in C.NAV_REDIRECTS.items():
            self.assertIn(new.split("/")[0], C.REGISTRY)

    def test_api_returns_tree(self):
        class Ctx:
            def q(self, k):
                return None
        r = C._core(None, "GET", "modules", Ctx(), {})
        self.assertIn("nav", r)
        self.assertIn("redirects", r)
        self.assertTrue(all("parent" in m for m in r["modules"]))


if __name__ == "__main__":
    unittest.main()
