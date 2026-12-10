"""BAGS-RETAIL (the admin 2026-11-25): the editor's free-cell pickers use only the open bag pages (24 x bag_num), refuse a
locked cell with a plain message, the character check warns about items on locked pages, and the maxer opens all pages
before it places anything. Pure tests (no database)."""
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import reborn  # noqa: E402
from modules import common, inventory, maxer as MX  # noqa: E402
import test_maxer_rewards_unit as T  # noqa: E402


def dump(bag_num, items=()):
    return {"character_base": [{"id": 7, "bag_num": bag_num, "warehouse_capacity": 40}],
            "character_items": [dict(r) for r in items]}


class OpenCells(unittest.TestCase):
    def test_open_cells_follow_bag_num(self):
        for pages, cells in ((1, 24), (2, 48), (3, 72), (4, 96)):
            self.assertEqual(common.open_bag_slots(dump(pages)), cells)
            self.assertEqual(reborn.open_bag_slots(dump(pages)), cells)
        self.assertEqual(common.open_bag_slots({"bag_num": 2}), 48, "a character_base row works too")
        self.assertEqual(common.open_bag_slots(dump(None)), 96, "missing bag_num = 4 pages, like the server and trigger")
        self.assertEqual(reborn.open_bag_slots({}), 96)
        self.assertEqual(common.open_bag_slots(dump(9)), 96)

    def test_locked_cell_is_a_plain_refusal(self):
        with self.assertRaises(common.Bad) as e:
            inventory._place_rules(dump(1), inventory.LOC_BAG, 30)
        self.assertIn("locked bag page", str(e.exception))
        self.assertIn("1 of 4 pages", str(e.exception))
        inventory._place_rules(dump(2), inventory.LOC_BAG, 30)       # open with two pages

    def test_bag_full_text_names_locked_pages(self):
        self.assertIn("only 1 of 4 bag pages", common.bag_full_text(dump(1), 0, 2))
        self.assertNotIn("pages", common.bag_full_text(dump(4), 0, 2))

    def test_place_items_stays_on_open_pages(self):
        grant = {"item": 4232, "qty": 150, "bound": 1, "quality": 1, "grade": 1, "attrs": [], "quest": 1, "name": "x"}
        rows = [T.bag_row(10 + s, s, 3876) for s in range(23)]
        out = MX.place_items(rows, [grant], T.policy, 24)
        self.assertEqual([(s, n) for s, _g, n in out["inserts"]], [(23, 99)], "only cell 23 is open and free")
        self.assertEqual([n for _g, n in out["chest"]], [51], "the rest goes to the Prize Chest, never cell 24+")

    def test_maxer_opens_pages_before_rewards(self):
        p = T.plan(T.char(level=10, bag_num=1), {"level": 10})
        self.assertIn("bag_num", p["sql"][0], "the character_base update (with bag_num) runs first")
        self.assertEqual(p["after"]["character_base"][0]["bag_num"], 4)


class UndoOrder(unittest.TestCase):
    def test_undo_closes_pages_after_items_move_back(self):
        before = {"character_base": [{"id": 7, "bag_num": 1, "inventory_revision": 1}],
                  "character_items": [{"id": 5, "user_id": 7, "item_location": 1, "slot_index": 3}]}
        now = {"character_base": [{"id": 7, "bag_num": 4, "inventory_revision": 2}],
               "character_items": [{"id": 5, "user_id": 7, "item_location": 1, "slot_index": 30}]}
        st = reborn.Reborn.restore_statements(None, before, now, tables=[("character_base", ("id",)),
                                                                          ("character_items", ("id",))], counters_map={})
        item = next(i for i, s in enumerate(st) if s.startswith("UPDATE character_items"))
        pages = next(i for i, s in enumerate(st) if "SET bag_num" in s)
        self.assertLess(item, pages, "the item moves back to page 1 before the pages close")
        self.assertFalse(any("bag_num = " in s or "\"bag_num\" = " in s for s in st[:item]))


if __name__ == "__main__":
    unittest.main()
