"""MAXER-SKILLS (the admin 26 Nov): "adds some false skills like athens getting transporter skills for sparta, peloponesse.
Newbie teleporter skill was never a real skill in the original to the suburbs." Pure tests (no database) of the one
rule in modules/skills.py, the maxer's skill families, the Natural check and "Remove invalid skills". The rig proof is
in docs/evidence/maxer-skills/."""
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from modules import skills as SK  # noqa: E402
from modules import natural as N  # noqa: E402
from modules import maxer as MX  # noqa: E402

ALL = [0, 1, 2, 3]


def sk(i, name, base, classes=ALL, level=None, minlv=1):
    return {"id": i, "name": name, "base": base, "classes": classes, "level": level, "minlv": minlv}


# the published content's portal / riding skills (ids, names and book Camp fields as on the live database)
CONTENT = {
    "skills": [sk(3060, "Book: Athens Portal", "Athens Portal"), sk(3061, "Portal: Newbie", "Portal: Newbie"),
               sk(3062, "Book: Sparta Portal", "Sparta Portal"), sk(3063, "Portal: Newbie", "Portal: Newbie"),
               sk(3064, "Book: Marathon Portal", "Marathon Portal", minlv=40),
               sk(3065, "Book: Peloponnesus Portal", "Peloponnesus Portal", minlv=40),
               sk(4904, "Book: Riding Skills", "Riding Skills", minlv=40),
               sk(509, "Book:Fireball 10", "Fireball", [3], 10), sk(508, "Book:Fireball 9", "Fireball", [3], 9),
               sk(9, "Book:Light Chop 10", "Light Chop", [0], 10)],
    "books": [{"item": 5803, "skill": 3060, "camp": "1"}, {"item": 5804, "skill": 3062, "camp": "0"},
              {"item": 5800, "skill": 3064, "camp": "1"}, {"item": 5801, "skill": 3065, "camp": "0"},
              {"item": 5802, "skill": 4904, "camp": None}, {"item": 6000, "skill": 509, "camp": None},
              {"item": 5999, "skill": 508, "camp": None}, {"item": 6300, "skill": 9, "camp": None}],
    "talents": [],
}
SPARTA, ATHENS = 0, 1


def rows(*ids, source="gwadmin-web"):
    return [{"skill_id": i, "skill_level": 1, "source": source} for i in ids]


class Rule(unittest.TestCase):
    def test_book_camps(self):
        c = SK.book_camps(CONTENT)
        self.assertEqual(c[3060], {1})
        self.assertEqual(c[3065], {0})
        self.assertIsNone(c[4904])
        self.assertNotIn(3061, c)
        self.assertNotIn(3063, c)

    def test_athens_mage(self):
        bad = {x["skill_id"]: x["rule"] for x in SK.invalid_skills(CONTENT, 3, ATHENS, rows(3060, 3061, 3062, 3063, 3064, 3065, 4904, 509, 9))}
        self.assertEqual(bad, {3061: "skill-retail", 3062: "skill-faction", 3063: "skill-retail", 3065: "skill-faction", 9: "skill-class"})

    def test_sparta_is_the_mirror(self):
        bad = {x["skill_id"]: x["rule"] for x in SK.invalid_skills(CONTENT, 0, SPARTA, rows(3060, 3062, 3064, 3065, 4904, 9))}
        self.assertEqual(bad, {3060: "skill-faction", 3064: "skill-faction"})

    def test_no_book_data_judges_only_the_class(self):
        c = dict(CONTENT, books=[])
        self.assertIsNone(SK.book_camps(c))
        self.assertEqual({x["skill_id"]: x["rule"] for x in SK.invalid_skills(c, 3, ATHENS, rows(3062, 3063, 9))}, {9: "skill-class"})

    def test_unpublished_skill(self):
        self.assertEqual(SK.invalid_skills(CONTENT, 3, ATHENS, rows(77777))[0]["rule"], "skill")

    def test_wording(self):
        self.assertEqual(SK.invalid_skill(CONTENT["skills"][2], 3, ATHENS, SK.book_camps(CONTENT))[1],
                         "A Sparta skill; this character is from Athens.")


class Families(unittest.TestCase):
    def setUp(self):
        self._content = SK.content
        SK.content = lambda ctx: CONTENT

    def tearDown(self):
        SK.content = self._content

    def test_maxer_families_are_real_and_own_faction(self):
        fam = SK.families_for(None, 3, ATHENS)
        self.assertEqual(sorted(fam), ["Athens Portal", "Fireball", "Marathon Portal", "Riding Skills"])
        # the bug: 3061 and 3063 share the base "Portal: Newbie", and skill_targets took the last one (3063, Sparta)
        targets = MX.skill_targets(fam, 200)
        self.assertNotIn("Portal: Newbie", targets)
        self.assertEqual(targets["Fireball"]["id"], 509)
        sparta = SK.families_for(None, 0, SPARTA)
        self.assertEqual(sorted(sparta), ["Light Chop", "Peloponnesus Portal", "Riding Skills", "Sparta Portal"])

    def test_without_camp_nothing_is_filtered(self):
        self.assertIn("Portal: Newbie", SK.families_for(None, 3))       # the Skills page can still show and forget them


class Natural(unittest.TestCase):
    def base(self, camp=ATHENS, prof=3, level=200):
        return {"fighter_job_lv": level, "profession": prof, "camp": camp}

    def test_flags_invalid_whoever_added_them(self):
        out = []
        N._skill_checks(self.base(), rows(3060, 3062, 3063, 3065, 4904, source="faction-starter"), CONTENT, out)
        self.assertEqual(sorted((f["rule"], f["where"]) for f in out), [
            ("skill-faction", "skill Book: Peloponnesus Portal (3065)"), ("skill-faction", "skill Book: Sparta Portal (3062)"),
            ("skill-retail", "skill Portal: Newbie (3063)")])
        self.assertEqual({f["severity"] for f in out if f["rule"] == "skill-retail"}, {"impossible"})

    def test_own_faction_is_clean(self):
        out = []
        N._skill_checks(self.base(), rows(3060, 3064, 4904, 509), CONTENT, out)
        self.assertEqual(out, [])


class RemovePlan(unittest.TestCase):
    def st(self, camp, *ids, prof=3):
        return {"base": {"id": 9, "name": "Tester", "profession": prof, "camp": camp}, "skills": rows(*ids)}

    def test_removes_only_invalid(self):
        p = SK.invalid_plan(CONTENT, self.st(ATHENS, 3060, 3062, 3063, 3064, 3065, 4904, 509))
        self.assertEqual([x["skill_id"] for x in p["remove"]], [3062, 3063, 3065])
        self.assertEqual(p["add"], [])
        self.assertEqual(p["character"]["camp"], "Athens")

    def test_gives_own_capital_portal_in_place_of_the_other(self):
        p = SK.invalid_plan(CONTENT, self.st(ATHENS, 3062, 509))
        self.assertEqual([x["skill_id"] for x in p["remove"]], [3062])
        self.assertEqual([x["skill_id"] for x in p["add"]], [3060])

    def test_no_capital_added_when_none_was_removed(self):
        p = SK.invalid_plan(CONTENT, self.st(ATHENS, 3063, 509))
        self.assertEqual(p["add"], [])

    def test_token_follows_the_rows(self):
        a = SK.invalid_plan(CONTENT, self.st(ATHENS, 3062, 3060))["token"]
        self.assertEqual(a, SK.invalid_plan(CONTENT, self.st(ATHENS, 3062, 3060))["token"])
        self.assertNotEqual(a, SK.invalid_plan(CONTENT, self.st(ATHENS, 3062, 3060, 3063))["token"])

    def test_nothing_to_remove(self):
        self.assertEqual(SK.invalid_plan(CONTENT, self.st(SPARTA, 3062, 3065, prof=0))["remove"], [])



class Routes(unittest.TestCase):
    """invalid_remove and set_skills with a fake ctx: token, grid guard, the write inside the transaction, learn/forget."""
    def setUp(self):
        self.saved = (SK.content, SK.char_state, SK.common.stage_point, SK.common.online_info)
        SK.content = lambda ctx: CONTENT
        self.state = {"base": {"id": 9, "name": "Tester", "profession": 3, "camp": ATHENS}, "skills": rows(3060, 3062, 3063, 509),
                      "grids": []}
        SK.char_state = lambda ctx, cid: self.state
        SK.common.stage_point = lambda *a, **k: None
        SK.common.online_info = lambda app, cid: {"online": False}

    def tearDown(self):
        SK.content, SK.char_state, SK.common.stage_point, SK.common.online_info = self.saved

    def ctx(self, body, now=None):
        test = self

        class Ctx:
            app = None

            def __init__(self):
                self.body = body
                self.writes = []

            def char_write(self, cid, action, build, fields=()):
                n = now or {"character_base": [dict(test.state["base"])], "character_skills": test.state["skills"]}
                self.writes.append((action, build(n)))
                return {"ok": True}
        return Ctx()

    def token(self):
        return SK.invalid_plan(CONTENT, self.state)["token"]

    def test_remove_writes_one_delete(self):
        c = self.ctx({"token": self.token()})
        r = SK.invalid_remove(c, 9)
        self.assertEqual([x["skill_id"] for x in r["removed"]], [3062, 3063])
        action, sql = c.writes[0]
        self.assertEqual(sql, ["DELETE FROM character_skills WHERE user_id = 9 AND skill_id IN (3062,3063)"])
        self.assertIn("Sparta Portal (#3062)", action)

    def test_wrong_token_is_a_conflict(self):
        with self.assertRaises(SK.common.Conflict):
            SK.invalid_remove(self.ctx({"token": "old"}), 9)

    def test_rows_changed_inside_the_transaction(self):
        now = {"character_base": [dict(self.state["base"])], "character_skills": rows(3060, 3062, 3063, 3065, 509)}
        with self.assertRaises(SK.common.Conflict):
            SK.invalid_remove(self.ctx({"token": self.token()}, now), 9)

    def test_attack_grid_guard(self):
        self.state["grids"] = [{"grid": 0, "level": 1, "kind": 306}]      # kind 306 = skill ids 3060-3064
        with self.assertRaises(SK.Bad):
            SK.invalid_remove(self.ctx({"token": self.token()}), 9)

    def test_nothing_to_remove(self):
        self.state["skills"] = rows(3060, 509)
        with self.assertRaises(SK.Bad):
            SK.invalid_remove(self.ctx({"token": self.token()}), 9)

    def test_set_skills_refuses_learning_but_allows_forgetting(self):
        with self.assertRaises(SK.Refused) as e:
            SK.set_skills(self.ctx({"set": {"Sparta Portal": 3062}}), 9)
        self.assertIn("A Sparta skill; this character is from Athens.", str(e.exception))
        c = self.ctx({"set": {"Sparta Portal": None}})
        SK.set_skills(c, 9)
        self.assertEqual(c.writes[0][1], ["DELETE FROM character_skills WHERE user_id = 9 AND skill_id IN (3062)"])


if __name__ == "__main__":
    unittest.main()
