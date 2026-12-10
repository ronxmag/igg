"""26 Nov (the admin, maxer item 4): a Lv140 Mage maxed to Lv147 wore Astral gear for Lv150-160; Apply stayed off and
every piece was listed twice. Pure tests (no database): the three gear choices (fit = default, raise, skip), the double
listing (Natural check + Item legality ran the same item rules), and findings that only changed because the level moved.
The shared "Best for class" rule (gearstats.class_best) is tested here too. The rig proof is in
docs/evidence/maxer-gear-modes/."""
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from modules import maxer as MX  # noqa: E402
from modules import gearstats as G  # noqa: E402
import test_maxer_rewards_unit as T  # noqa: E402

T.ITEMS.update({
    5001: {"name": "Astral Wand", "slot": 10, "classes": [3], "minlv": 150, "overlap": 1},
    5002: {"name": "Cap5002", "slot": 0, "classes": [3], "minlv": 160, "overlap": 1},
    5003: {"name": "Astral Boots", "slot": 6, "classes": [3], "minlv": 156, "overlap": 1},
    5004: {"name": "Warrior Helm Lv170", "slot": 0, "classes": [0], "minlv": 170, "overlap": 1},
    5005: {"name": "Mount Coronet", "slot": 15, "classes": [], "minlv": 180, "overlap": 1},
})
OFF = dict(T.OPTS, skills=False, talent_rank=0, zodiac=False, gear=False, capacity=False, quests=False, rewards=False,
           preset=False, swap=False, mount=False, pets=False, warehouse=False, bags=False)


def worn(i, slot, pid):
    return {"id": i, "user_id": 7, "item_location": 0, "slot_index": slot, "prop_id": pid, "stack": 1, "bound": 0,
            "item_quality": 20, "item_grade": 25, "item_exp": 0}


def heroii(**kw):
    kw = dict({"level": 140, "bag_num": 4}, **kw)
    return T.char(prof=3, items=[worn(1, 10, 5001), worn(2, 0, 5002), worn(3, 6, 5003)], **kw)


def plan(d, o, hooks=None):
    o = MX.effective(dict(OFF, **o), d, T.meta_of)
    return MX.build_plan(d, o, {}, [], T.RULES, {}, T.meta_of, T.rw(), None, hooks), o


class Modes(unittest.TestCase):
    def test_default_is_fit_and_choice_is_checked(self):
        self.assertEqual(MX.options({})["gear_mode"], "fit")
        for m in ("fit", "raise", "skip"):
            self.assertEqual(MX.options({"gear_mode": m})["gear_mode"], m)
        with self.assertRaises(MX.Bad):
            MX.options({"gear_mode": "b"})

    def test_unfit_worn_counts_own_class_ordinary_slots_only(self):
        d = heroii()
        d["character_items"] += [worn(4, 1, 5004), worn(5, 15, 5005)]      # another class's helm, mount gear
        self.assertEqual([r["prop_id"] for r in MX.unfit_worn(d["character_items"], 147, T.meta_of, 3)], [5002, 5003, 5001])
        self.assertEqual(MX.unfit_worn(d["character_items"], 160, T.meta_of, 3), [])

    def test_raise_level(self):
        lvl, why = MX.raise_level(heroii(), 147, T.meta_of)
        self.assertEqual(lvl, 160)
        self.assertIn(("Cap5002 (no name in the client)", 160), why)
        self.assertEqual(MX.raise_level(heroii(), 160, T.meta_of), (160, []))

    def test_fit_moves_unfit_gear_to_the_bag_as_it_is(self):
        p, o = plan(heroii(), {"level": 147, "gear_mode": "fit", "gear": True, "preset": True})
        self.assertEqual(o["level"], 147)
        moves = [s for s in p["sql"] if s.startswith("UPDATE character_items SET item_location = 1")]
        self.assertEqual(len(moves), 3)
        self.assertFalse(any("item_quality" in s and "UPDATE" in s and "item_location = 0" in s for s in p["sql"]))
        rows = {r["prop_id"]: r for r in p["after"]["character_items"]}
        self.assertTrue(all(rows[x]["item_location"] == 1 for x in (5001, 5002, 5003)))
        self.assertTrue(all((rows[x]["item_quality"], rows[x]["item_grade"]) == (20, 25) for x in (5001, 5002, 5003)))
        self.assertIn("3 worn pieces need a higher level than 147 and go to the bag", " ".join(p["sections"]["fit"]))
        self.assertEqual(p["after"]["character_base"][0]["fighter_job_lv"], 147)

    def test_fit_with_a_full_bag_keeps_them_on(self):
        d = heroii(bag_num=1)
        d["character_items"] += [dict(T.bag_row(100 + n, n, 4232), user_id=7) for n in range(24)]
        p, _o = plan(d, {"level": 147, "gear_mode": "fit", "gear": True, "preset": True})
        self.assertIn("Kept on and left as they are, the bag is full", p["notes"]["fit"][0])
        self.assertFalse(any("item_location = 1" in s for s in p["sql"]))

    def test_fit_without_the_preset_line_keeps_them_on(self):
        # review 26 Nov: nothing would refill the slots, so the pieces stay on with a note saying which line to tick
        p, _o = plan(heroii(), {"level": 147, "gear_mode": "fit", "gear": True, "swap": True})
        self.assertFalse(any("item_location = 1" in s for s in p["sql"]))
        self.assertIn('tick "Worn gear: fill empty slots"', p["notes"]["fit"][0])

    def test_fit_is_undone_when_the_preset_cannot_run(self):
        seen = []

        def preset(after, level):
            seen.append(sorted(int(r["item_location"]) for r in after["character_items"]))
            return {"notes": [("preset", "Left out: no gear")], "failed": True}
        p, _o = plan(heroii(), {"level": 147, "gear_mode": "fit", "gear": True, "preset": True}, {"preset": preset})
        self.assertEqual(seen, [[1, 1, 1]])                            # the preset saw the slots emptied
        self.assertFalse(any("item_location = 1" in s for s in p["sql"]))
        self.assertTrue(all(int(r["item_location"]) == 0 for r in p["after"]["character_items"]))
        self.assertIn("could not run", " ".join(p["notes"]["fit"]))
        self.assertNotIn("fit", p["sections"])

    def test_fit_says_which_slots_stay_empty(self):
        # with no hook nothing refills the slots: the note names them
        p, _o = plan(heroii(), {"level": 147, "gear_mode": "fit", "gear": True, "preset": True})
        self.assertIn("Left empty by the worn-gear line (nothing it could fit at level 147)", " ".join(p["notes"]["fit"]))

    def test_fit_moves_go_before_the_preset_statements(self):
        def preset(after, level):
            return {"sql": ["INSERT INTO character_items (slot_index) VALUES (10)"], "lines": [("preset", "filled")]}
        p, _o = plan(heroii(), {"level": 147, "gear_mode": "fit", "gear": True, "preset": True}, {"preset": preset})
        moves = [i for i, s in enumerate(p["sql"]) if "item_location = 1" in s]
        ins = p["sql"].index("INSERT INTO character_items (slot_index) VALUES (10)")
        self.assertTrue(moves and max(moves) < ins)

    def test_raise_lifts_the_level_to_the_worn_set(self):
        p, o = plan(heroii(), {"level": 147, "gear_mode": "raise", "gear": True})
        self.assertEqual((o["level"], o["asked_level"]), (160, 147))
        self.assertEqual(p["after"]["character_base"][0]["fighter_job_lv"], 160)
        self.assertIn("Level 160 instead of 147, so the worn gear fits", p["sections"]["fit"][0])
        self.assertFalse(any("item_location = 1" in s for s in p["sql"]))
        rows = {r["prop_id"]: r for r in p["after"]["character_items"]}
        self.assertTrue(all(rows[x]["item_location"] == 0 for x in (5001, 5002, 5003)))

    def test_raise_never_goes_past_200(self):
        d = heroii(level=150)
        T.ITEMS[5006] = {"name": "Over Cap", "slot": 1, "classes": [3], "minlv": 250, "overlap": 1}
        d["character_items"].append(worn(6, 1, 5006))
        try:
            self.assertEqual(MX.effective(dict(OFF, level=150, gear_mode="raise"), d, T.meta_of)["level"], 200)
        finally:
            del T.ITEMS[5006]

    def test_raise_says_what_stays_above_200(self):
        T.ITEMS[5006] = {"name": "Over Cap", "slot": 1, "classes": [3], "minlv": 250, "overlap": 1}
        try:
            d = heroii(level=150)
            d["character_items"].append(worn(6, 1, 5006))
            p, o = plan(d, {"level": 150, "gear_mode": "raise", "gear": True})
            self.assertEqual(o["level"], 200)
            self.assertIn("Still above level 200 (the top level), left as they are: Over Cap (Lv250)", p["notes"]["fit"][0])
        finally:
            del T.ITEMS[5006]

    def test_skip_leaves_them_exactly(self):
        p, o = plan(heroii(), {"level": 147, "gear_mode": "skip", "gear": True})
        self.assertEqual(o["level"], 147)
        self.assertFalse(any("character_items" in s for s in p["sql"]))
        self.assertIn("Left exactly as they are (need a higher level than 147)", p["notes"]["fit"][0])
        self.assertNotIn("not maxed", " ".join(p["warnings"]))        # one note, not a second one per piece


class Findings(unittest.TestCase):
    NAT = [{"severity": "unnatural", "rule": "equip-level", "where": "Astral Wand", "message": "Worn at level 147; it needs level 150."},
           {"severity": "unnatural", "rule": "level", "where": "level", "message": "something else"}]
    LEG = [{"rule": "equip-level", "where": "Astral Wand (worn: Weapon)", "key": "item Astral Wand",
            "message": "Worn at level 147; it needs level 150.", "severity": "unnatural"}]

    def test_each_item_problem_is_listed_once(self):
        got = MX.merge_findings(self.NAT, self.LEG)
        self.assertEqual([f["where"] for f in got], ["level", "Astral Wand (worn: Weapon)"])

    def test_two_rings_stay_two(self):
        nat = [dict(self.NAT[0], where="Ring"), dict(self.NAT[0], where="Ring")]
        leg = [dict(self.LEG[0], key="item Ring", where="Ring (worn: Ring)"), dict(self.LEG[0], key="item Ring", where="Ring (worn: Ring 2)")]
        self.assertEqual(len(MX.merge_findings(nat, leg)), 2)

    def test_a_level_change_does_not_make_an_old_finding_new(self):
        before = [dict(self.LEG[0], message="Worn at level 140; it needs level 150.")]
        self.assertEqual(MX._new_findings(before, self.LEG), [])
        self.assertEqual(len(MX._new_findings([], self.LEG)), 1)
        # only the character's level is masked: a socket count the maxer raised is a new problem (review 26 Nov)
        sock = {"rule": "sockets", "key": "item Astral Wand", "where": "Astral Wand (worn: Weapon)", "message": "5 holy sockets; the client has 4."}
        self.assertEqual(len(MX._new_findings([sock], [dict(sock, message="6 holy sockets; the client has 4.")])), 1)
        # findings that are not about an item still match exactly
        self.assertEqual(len(MX._new_findings([dict(self.NAT[1], message="x 1")], [dict(self.NAT[1], message="x 2")])), 1)


def opt(key, ids):
    return {"key": key, "label": key, "levels": [{"level": n + 1, "id": a} for n, a in enumerate(ids)]}


class BestForClass(unittest.TestCase):
    RING = [opt("patk", [0, 1, 2, 3, 4]), opt("matk", [20, 21, 22, 23, 24]), opt("crit", [60]), opt("pdmg", [80]),
            opt("mdmg", [90]), opt("hitbuff", [110]), opt("maxhp", [130, 131, 132, 133, 134])]

    def test_class_set_and_top_level(self):
        got = G.class_best(self.RING, 3)
        self.assertEqual([o["key"] for o in got], ["matk", "mdmg", "crit", "hitbuff"])
        self.assertEqual(got[0]["pick"]["id"], 24)
        self.assertEqual([o["key"] for o in G.class_best(self.RING, 0)], ["patk", "pdmg", "crit", "hitbuff"])

    def test_never_a_stat_the_item_cannot_roll(self):
        # the client says this ring rolls no Crit Bonus: the next best family takes its place
        got = [o["key"] for o in G.class_best(self.RING, 3, allowed=[20, 90, 110, 130])]
        self.assertEqual(got, ["matk", "mdmg", "hitbuff", "maxhp"])
        self.assertNotIn("crit", got)

    def test_count(self):
        self.assertEqual(len(G.class_best(self.RING, 2, n=2)), 2)


if __name__ == "__main__":
    unittest.main()
