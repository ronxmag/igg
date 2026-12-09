#!/usr/bin/env python3
"""Unit test (no database): B7 - every Natural check finding carries a Fix (an existing route of the right editor) and/or
a link to that editor with the character (and pet / tab) selected; item findings are Item legality's own (so its fix
route accepts the picks unchanged); a stack above 99 is a finding even when the item's data stacks higher.
    python3 -I tests/test_natural_fixes_unit.py"""
import os, sys, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
from modules import natural as N, legality as LG  # noqa: E402

B = {"id": 7, "fighter_job_lv": 50, "fighter_job_exp": 0, "fighter_level_sealed": False, "zodiac_level": 1, "zodiac_energy": 0,
     "profession": 0, "camp": 1}
CONTENT = {"skills": [{"id": 1, "name": "Slash", "base": "Slash", "classes": [0], "minlv": 40},
                      {"id": 2, "name": "Late", "base": "Late", "classes": [0], "minlv": 60}],
           "talents": [{"id": 10, "name": "A", "class": 0, "prefix": 0, "prefix_rank": 0}, {"id": 12, "name": "C", "class": 3}]}
META = {100: {"name": "Sword", "server": True, "overlap": 1, "slot": 1, "minlv": 60, "classes": [3]},
        200: {"name": "Potion", "server": True, "overlap": 99, "slot": -1, "minlv": 0, "classes": []},
        500: {"name": "Stone", "server": True, "overlap": 250, "slot": -1, "minlv": 0, "classes": []}}
CLIENT = {"100": {"max_quality": 10, "max_grade": 12, "append_attributes": [40]}}
ATTRS = {"40": {"max": 25}}


def item(**kw):
    r = dict(id=1, prop_id=200, stack=1, item_quality=1, item_grade=1, item_location=1, slot_index=3, holy_socket_count=0)
    r.update(kw)
    return r


def items(*rows):
    out = []
    N._item_checks(B, list(rows), META.__getitem__, CLIENT, ATTRS, 0, out)
    return out


class Fixes(unittest.TestCase):
    def test_every_finding_has_an_action(self):
        out = []
        N._base_checks(dict(B, fighter_job_exp=10 ** 9, zodiac_energy=10 ** 9), out)
        N._skill_checks(B, [{"skill_id": 2}, {"skill_id": 9}], CONTENT, out)
        N._talent_checks(B, [{"talent_id": 10, "rank": 101}, {"talent_id": 12, "rank": 1}, {"talent_id": 99, "rank": 1}], CONTENT, out)
        out += items(item(id=5, prop_id=100, item_location=0, item_quality=15), item(id=6, stack=150))
        N._pet_checks([{"id": 3, "name": "Rex", "activity_state": "owned", "level": 130, "experience": 1, "rank": 1, "revision": 4}], {}, out, 7)
        self.assertTrue(out)
        for f in out:
            self.assertTrue(f.get("fix") or f.get("open"), f)
            if f.get("open"):
                self.assertTrue(f["open"]["href"].startswith("#/") and "/7" in f["open"]["href"], f)

    def test_base_fixes_use_the_editor_routes(self):
        out = []
        N._base_checks(dict(B, fighter_job_exp=10 ** 9), out)
        f = out[0]
        self.assertEqual(f["fix"]["api"], "character/save/7")
        self.assertEqual(f["fix"]["body"]["expected"], {"fighter_job_exp": 10 ** 9})
        self.assertLess(f["fix"]["body"]["values"]["fighter_job_exp"], 10 ** 9)

    def test_skill_and_talent(self):
        out = []
        N._skill_checks(B, [{"skill_id": 2}], CONTENT, out)
        self.assertEqual(out[0]["fix"]["body"], {"set": {"Late": None}, "expected": {"Late": 2}})
        self.assertTrue(out[0]["fix"].get("confirm"))
        out = []
        N._talent_checks(B, [{"talent_id": 10, "rank": 101}, {"talent_id": 12, "rank": 1}], CONTENT, out)
        rank = next(f for f in out if f["rule"] == "talent-rank")
        self.assertEqual(rank["fix"]["body"], {"ranks": {"10": 100}, "expected": {"10": 101}})
        other = next(f for f in out if f["rule"] == "talent-class")
        self.assertNotIn("fix", other)                   # the Talents route refuses another class's talent: a link only
        self.assertEqual(other["open"]["href"], "#/skills/7/talents")

    def test_item_picks_match_legality(self):
        out = items(item(id=5, prop_id=100, item_location=0, item_quality=15))
        q = next(f for f in out if f["rule"] == "quality")
        self.assertEqual(q["fix"]["api"], "legality/fix/7")
        self.assertEqual(q["fix"]["body"], {"picks": [{"row": 5, "rule": "quality"}]})
        self.assertEqual(q["where"], "Sword")            # maxer.merge_findings keys on the item name
        # legality._plan must find the very finding the pick names
        rows = [item(id=5, prop_id=100, item_location=0, item_quality=15)]
        lf = LG.item_findings(B, rows, META.__getitem__, CLIENT, ATTRS)
        plan, _ = LG._plan({"character_items": rows}, lf, [dict(q["fix"]["body"]["picks"][0])])
        self.assertEqual(plan[0][1], "clamp")
        lvl = next(f for f in out if f["rule"] == "equip-level")
        self.assertNotIn("fix", lvl)                      # only Remove helps: a confirmed button, not "Fix"
        self.assertEqual(lvl["fixes"][0]["label"], "Remove")
        self.assertTrue(lvl["fixes"][0]["confirm"])

    def test_pet(self):
        out = []
        N._pet_checks([{"id": 3, "name": "Rex", "activity_state": "owned", "level": 130, "experience": 1, "rank": 1, "revision": 4}], {}, out, 7)
        self.assertEqual(out[0]["fix"]["api"], "pets/pet/7/edit")
        self.assertEqual(out[0]["fix"]["body"]["fields"], {"level": 120})
        self.assertEqual(out[0]["fix"]["body"]["revision"], 4)
        self.assertEqual(out[0]["open"]["href"], "#/pets/7?pet=3")


class StackCap(unittest.TestCase):
    def test_stack_above_99_even_when_the_item_stacks_higher(self):
        f = [x for x in LG.item_findings(B, [item(id=8, prop_id=500, stack=150)], META.__getitem__, CLIENT, ATTRS) if x["rule"] == "stack"]
        self.assertEqual(len(f), 1)
        self.assertEqual(f[0]["value"], 99)
        self.assertEqual(LG._set_values(f[0], "clamp"), {"stack": 99})
        self.assertFalse([x for x in LG.item_findings(B, [item(id=8, prop_id=500, stack=99)], META.__getitem__, CLIENT, ATTRS)])

    def test_over_its_own_stack_is_one_finding(self):
        f = [x for x in LG.item_findings(B, [item(id=8, prop_id=200, stack=150)], META.__getitem__, CLIENT, ATTRS) if x["rule"] == "stack"]
        self.assertEqual(len(f), 1)
        self.assertEqual(f[0]["value"], 99)


if __name__ == "__main__":
    unittest.main()
