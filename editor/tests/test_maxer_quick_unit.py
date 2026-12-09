"""25 Nov (the admin): the one-click quick-max inside the Character maxer. Pure tests (no database): findings matching after a
move, the hook order and the single holy-suit recompute, information notes kept out of the changes, pets, mount level,
the preview token. The database-backed parts (presets, adder, keys) were proven on the rig (see the branch's HANDOFF)."""
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from modules import maxer as MX  # noqa: E402
import test_maxer_rewards_unit as T  # noqa: E402

OFF = dict(T.OPTS, skills=False, talent_rank=0, zodiac=False, gear=False, capacity=False, quests=False, rewards=False,
           preset=False, swap=False, mount=False, pets=False, warehouse=False)


def plan(d, o, hooks=None, checker=None):
    return MX.build_plan(d, dict(OFF, **o), {}, [], T.RULES, {}, T.meta_of, T.rw(), checker, hooks)


class Quick(unittest.TestCase):
    def test_options_know_every_line(self):
        o = MX.options({"swap": 0, "pets": 1})
        self.assertIs(o["swap"], False)
        self.assertIs(o["pets"], True)
        self.assertIs(MX.options({"bags": 0})["bags"], False)   # BAGS-RETAIL: its own tickable line
        with self.assertRaises(MX.Bad):
            MX.options({"nonsense": True})

    def test_moved_item_keeps_its_old_finding(self):
        before = [{"rule": "sockets", "where": "Sun Crown (worn, Helmet)", "key": "item Sun Crown", "message": "6 holy sockets"}]
        after = [{"rule": "sockets", "where": "Sun Crown (Bag I, cell 3)", "key": "item Sun Crown", "message": "6 holy sockets"}]
        self.assertEqual(MX._new_findings(before, after), [])
        two = after + [dict(after[0], where="Sun Crown (Bag I, cell 4)")]
        self.assertEqual(len(MX._new_findings(before, two)), 1)       # a second one is new

    def test_hooks_order_recompute_once_and_notes(self):
        seen = []

        def preset(after, level):
            seen.append(("preset", level))
            return {"sql": ["UPDATE character_items SET prop_id = 1 WHERE id = 1"], "lines": [("preset", "filled")]}

        def tail(after, level):
            seen.append(("tail", level))
            return {"sql": ["UPDATE character_items SET prop_id = 2 WHERE id = 2"], "lines": [("mount", "mount")],
                    "notes": [("bags", "already open")], "warnings": ["w", "w"]}
        p = plan(T.char(level=10), {"level": 50}, {"preset": preset, "tail": tail})
        self.assertEqual(seen, [("preset", 50), ("tail", 50)])
        rec = [i for i, x in enumerate(p["sql"]) if "recompute_character_holy_suit_points" in x]
        self.assertEqual(len(rec), 1)
        self.assertEqual(rec[0], len(p["sql"]) - 1)                  # after every item statement
        self.assertNotIn("already open", " ".join(p["changes"]))
        self.assertEqual(p["notes"], {"bags": ["already open"]})
        self.assertEqual(p["warnings"], ["w (2 pieces)"])

    def test_nothing_but_notes_writes_nothing(self):
        p = plan(T.char(level=10), {"level": 10}, {"tail": lambda after, level: {"notes": [("bags", "open")]}})
        self.assertEqual(p["sql"], [])
        self.assertFalse(MX._public(p)["can_apply"])

    def test_bags_open_all_pages_first(self):
        # BAGS-RETAIL: a character with fewer than 4 bag pages gets all 4, as a real change, before any item statement
        p = plan(T.char(level=10, bag_num=1), {"level": 10})
        self.assertTrue(p["sql"], "opening the bags is a write")
        self.assertIn("bag_num", p["sql"][0])
        self.assertIn("4", p["sql"][0])
        self.assertTrue(any("Bags: all 4 pages open (was 1" in c for c in p["changes"]))
        self.assertTrue(MX._public(p)["can_apply"])

    def test_bags_unticked_leaves_pages_and_uses_open_cells(self):
        p = plan(T.char(level=10, bag_num=1), {"level": 10, "bags": False})
        self.assertFalse(any("bag_num" in s for s in p["sql"]))
        self.assertEqual(p["notes"]["bags"], ["Bag pages left at 1 (24 cells): items go only into the open cells"])

    def test_bags_already_open_is_a_note(self):
        p = plan(T.char(level=10, bag_num=4), {"level": 10})
        self.assertEqual(p["sql"], [])
        self.assertEqual(p["notes"], {"bags": ["All 4 bag pages (96 cells) are already open"]})
        self.assertFalse(any("Bags" in c for c in p["changes"]))

    def test_token_follows_the_sql(self):
        a = plan(T.char(level=10), {"level": 20})
        b = plan(T.char(level=10), {"level": 20})
        c = plan(T.char(level=10), {"level": 30})
        self.assertEqual(MX._token(a), MX._token(b))
        self.assertNotEqual(MX._token(a), MX._token(c))

    def test_mount_level(self):
        self.assertIsNone(MX.mount_level(39))
        self.assertEqual([MX.mount_level(x) for x in (40, 49, 125, 200)], [40, 40, 120, 120])

    def test_pet_targets(self):
        pets = [{"id": 1, "name": "A", "level": 50, "satiety": 100, "amity": 100, "activity_state": "owned"},
                {"id": 2, "name": "B", "level": 120, "satiety": 100, "amity": 100, "activity_state": "owned"},
                {"id": 3, "name": "C", "level": 120, "satiety": 40, "amity": 100, "activity_state": "owned"},
                {"id": 4, "name": "D", "level": 10, "satiety": 100, "amity": 100, "activity_state": "owned"},
                {"id": 5, "name": "E", "level": 10, "satiety": 100, "amity": 100, "activity_state": "released"}]
        stats = [{"pet_id": 1, "stat_code": c} for c in range(6)]
        got = [p["name"] for p, _s in MX.pet_targets(pets, stats, {4}, 120)]
        self.assertEqual(got, ["A", "C"])                            # B is full, D is sealed, E is not owned
        self.assertEqual(len(MX.pet_targets(pets, stats, set(), 120)[0][1]), 6)



class Mounts(unittest.TestCase):
    def test_special_variant_is_not_a_level_mount(self):
        from modules import mount_gear as MG
        fams = [{"id": "greeksteed", "ids": [14220, 14228, 14229], "levels": {40: 14220, 120: 14228}}]
        self.assertEqual(MG.levelled_family(fams, 14228)["id"], "greeksteed")
        self.assertIsNone(MG.levelled_family(fams, 14229))         # the special (faster) variant
        self.assertEqual(MG.family_of(fams, 14229)["id"], "greeksteed")


class Sockets(unittest.TestCase):
    def test_trim_follows_the_drilling_levels(self):
        def item(n):
            d = {"holy_socket_count": n}
            for i in range(1, 7):
                d.update({"holy_socket%d_effect_id" % i: 9, "holy_socket%d_level" % i: 10, "holy_socket%d_value" % i: 5})
            return d
        for lvl, want in ((1, 0), (99, 0), (100, 1), (119, 1), (120, 2), (139, 2), (140, 4), (200, 4)):
            it = item(4)
            self.assertEqual(MX.socket_trim(it, lvl), want, lvl)
            self.assertEqual(it["holy_socket_count"], want)
            self.assertIsNone(it["holy_socket%d_effect_id" % (want + 1)])
        it = item(2)
        self.assertEqual(MX.socket_trim(it, 200), 2)            # never adds sockets


if __name__ == "__main__":
    unittest.main()
