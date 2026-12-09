"""CLASS-AUTOSKILL (the admin 26 Nov): "auto skilling for classes of best skills". Pure tests (no database) of
skills.autoskill_plan / autoskill_apply over the real published skill content (fixtures/autoskill_content.json, exported
from a rig copy of live, gameplay revision AEC094E6...). The rig proof is in docs/evidence/class-autoskill/."""
import json
import os
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
from modules import skills as SK  # noqa: E402
from modules import maxer as MX  # noqa: E402

with open(os.path.join(HERE, "fixtures", "autoskill_content.json"), encoding="utf-8") as f:
    CONTENT = json.load(f)
for _s in CONTENT["skills"]:
    _s["classes"] = [int(x) for x in _s["classes"]]
BY_ID = {s["id"]: s for s in CONTENT["skills"]}
SPARTA, ATHENS = 0, 1
LEVELS = [1, 39, 40, 100, 131, 140, 200]
FOREIGN_PORTALS = {SPARTA: {3060, 3064}, ATHENS: {3062, 3065}}
NEWBIE = {3061, 3063}


def state(prof, camp, level, ids=(), source="gwadmin-web", grids=()):
    return {"base": {"id": 9, "name": "Tester", "profession": prof, "camp": camp, "level": level, "lifecycle_state": "active"},
            "skills": [{"skill_id": i, "skill_level": max(1, BY_ID[i]["level"] or 1), "source": source} for i in ids],
            "grids": list(grids)}


def apply(st, plan):
    gone = {i for ch in plan["changes"] for i in ch["from_ids"]}
    ids = [int(r["skill_id"]) for r in st["skills"] if int(r["skill_id"]) not in gone] + [ch["to"]["id"] for ch in plan["changes"]]
    return state(st["base"]["profession"], st["base"]["camp"], st["base"]["level"], ids)


def family_counts(prof, ids):
    out = {}
    for i in ids:
        out[BY_ID[i]["base"]] = out.get(BY_ID[i]["base"], 0) + 1
    return out


class Plan(unittest.TestCase):
    def test_every_class_camp_and_level(self):
        for prof in range(4):
            for camp in (SPARTA, ATHENS):
                for lv in LEVELS:
                    with self.subTest(prof=prof, camp=camp, level=lv):
                        st = state(prof, camp, lv, [3062 if camp == SPARTA else 3060])
                        p = SK.autoskill_plan(CONTENT, st)
                        after = p["after"]
                        # one row per family, nothing from another faction, no Portal: Newbie
                        self.assertTrue(all(n == 1 for n in family_counts(prof, after).values()), after)
                        self.assertFalse(set(after) & (FOREIGN_PORTALS[camp] | NEWBIE))
                        # every skill is the class's, its book readable at this level, the top such rank of its family
                        for i in after:
                            s = BY_ID[i]
                            self.assertIn(prof, s["classes"])
                            self.assertLessEqual(s["minlv"] or 1, lv)
                            higher = [m for m in CONTENT["skills"] if m["base"] == s["base"] and (m["level"] or 0) > (s["level"] or 0)
                                      and (m["minlv"] or 1) <= lv]
                            self.assertEqual(higher, [], (s["name"], lv))
                        self.assertEqual(p["natural_new"], [])
                        # a second run changes nothing
                        self.assertEqual(SK.autoskill_plan(CONTENT, apply(st, p))["changes"], [])

    def test_level_200_counts(self):
        # Warrior 10, Champion 11, Priest (2) 12, Mage (3) 11 class families + capital portal, Lv40 portal, Riding
        for prof, n in ((0, 10), (1, 11), (2, 12), (3, 11)):
            p = SK.autoskill_plan(CONTENT, state(prof, ATHENS, 200))
            self.assertEqual(len(p["after"]), n + 3)
            self.assertTrue({3060, 3064, 4904} <= set(p["after"]))
            self.assertTrue(all(BY_ID[i]["level"] in (5, None) for i in p["after"]))

    def test_level_39_has_no_lv40_skills(self):
        p = SK.autoskill_plan(CONTENT, state(3, SPARTA, 39))
        self.assertFalse({3065, 4904} & set(p["after"]))
        self.assertIn(3062, p["after"])
        self.assertIn("Peloponnesus Portal", [x["base"] for x in p["later"]])

    def test_never_lowers_a_gm_rank(self):
        # a Lv 30 Mage given Ice Shot 5 (book Lv 131) keeps it; the other families are raised
        st = state(2, ATHENS, 30, [804, 750, 3060])
        p = SK.autoskill_plan(CONTENT, st)
        self.assertIn(804, p["after"])
        self.assertEqual([k["skill_id"] for k in p["kept"]], [804])
        self.assertNotIn("Ice Shot", [c["base"] for c in p["changes"]])
        self.assertIn(750, p["after"])            # Heal 2 needs Lv 34: Heal 1 stays
        self.assertEqual(p["natural_new"], [])

    def test_raise_and_learn_kinds(self):
        st = state(0, SPARTA, 50, [0, 3062])
        p = SK.autoskill_plan(CONTENT, st)
        kinds = {c["base"]: c["kind"] for c in p["changes"]}
        self.assertEqual(kinds["Light Chop"], "raise")
        self.assertEqual(kinds["Stun"], "learn")
        lc = next(c for c in p["changes"] if c["base"] == "Light Chop")
        self.assertEqual((lc["from_ids"], lc["to"]["id"]), ([0], 3))     # Light Chop 4 (Lv 45)

    def test_duplicate_family_rows_are_tidied(self):
        st = state(3, ATHENS, 200, [500, 504, 3060])
        p = SK.autoskill_plan(CONTENT, st)
        fb = next(c for c in p["changes"] if c["base"] == "Fireball")
        self.assertEqual((fb["kind"], sorted(fb["from_ids"]), fb["to"]["id"]), ("tidy", [500, 504], 504))

    def test_invalid_skills_are_listed_not_touched(self):
        st = state(1, ATHENS, 100, [3060, 3062, 3061])
        p = SK.autoskill_plan(CONTENT, st)
        self.assertEqual(sorted(x["skill_id"] for x in p["invalid"]), [3061, 3062])
        self.assertTrue({3061, 3062} <= set(p["after"]))
        self.assertFalse({c["base"] for c in p["changes"]} & {"Sparta Portal", "Portal: Newbie"})

    def test_server_granted_riding_under_40_is_kept(self):
        st = state(0, SPARTA, 39, [0, 3062])
        st["skills"].append({"skill_id": 4904, "skill_level": 1, "source": "mount-compatibility"})
        p = SK.autoskill_plan(CONTENT, st)
        k = next(x for x in p["kept"] if x["skill_id"] == 4904)
        self.assertTrue(k["why"].startswith("given by the server"), k["why"])
        self.assertIn(4904, p["after"])

    def test_missing_capital_portal_is_learned(self):
        p = SK.autoskill_plan(CONTENT, state(0, SPARTA, 1))
        self.assertIn(3062, p["after"])
        self.assertNotIn(3060, p["after"])

    def test_token_follows_level_and_rows(self):
        a = SK.autoskill_plan(CONTENT, state(0, SPARTA, 50, [0]))["token"]
        self.assertNotEqual(a, SK.autoskill_plan(CONTENT, state(0, SPARTA, 51, [0]))["token"])
        self.assertNotEqual(a, SK.autoskill_plan(CONTENT, state(0, SPARTA, 50, [1]))["token"])

    def test_maxer_uses_the_same_rule(self):
        fams = SK.real_families(CONTENT, 2, ATHENS)
        self.assertEqual(MX.skill_targets(fams, 75), SK.top_skills(fams, 75))

    def test_attack_grid_family_stays_learned(self):
        # raising a family keeps an id in the same Kind range, so a zodiac attack grid holding it stays legal
        st = state(0, SPARTA, 200, [10, 3062])          # Whirlwind 1 = Kind 20001 (ids 10-14)
        p = SK.autoskill_plan(CONTENT, st)
        self.assertTrue(set(SK.kind_family_ids(20001)) & set(p["after"]))


class Apply(unittest.TestCase):
    def setUp(self):
        self.saved = (SK.content, SK.char_state, SK.common.stage_point, SK.common.online_info)
        self.state = state(2, ATHENS, 60, [800, 3060])
        SK.content = lambda ctx: CONTENT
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
                b = dict(test.state["base"], fighter_job_lv=test.state["base"]["level"])
                n = now or {"character_base": [b], "character_skills": test.state["skills"]}
                self.writes.append((action, build(n), fields))
                return {"ok": True}
        return Ctx()

    def token(self):
        return SK.autoskill_plan(CONTENT, self.state)["token"]

    def test_apply_writes_one_row_per_family(self):
        c = self.ctx({"token": self.token()})
        r = SK.autoskill_apply(c, 9)
        action, sql, fields = c.writes[0]
        self.assertEqual(fields, ["character_skills.*"])
        self.assertTrue(action.startswith("auto-skill (best for class): "))
        self.assertEqual(sql[0], "DELETE FROM character_skills WHERE user_id = 9 AND skill_id IN (800,801,802,803,804)")
        self.assertEqual(sql[1], "INSERT INTO character_skills (user_id, skill_id, skill_level, source) VALUES (9, 803, 4, 'gwadmin-web')")
        self.assertEqual(len(sql), 2 * len(r["changes"]))

    def test_stale_token(self):
        with self.assertRaises(SK.common.Conflict):
            SK.autoskill_apply(self.ctx({"token": "old"}), 9)

    def test_level_changed_inside_the_transaction(self):
        b = dict(self.state["base"], fighter_job_lv=61)
        now = {"character_base": [b], "character_skills": self.state["skills"]}
        with self.assertRaises(SK.common.Conflict):
            SK.autoskill_apply(self.ctx({"token": self.token()}, now), 9)

    def test_nothing_to_do(self):
        self.state = apply(self.state, SK.autoskill_plan(CONTENT, self.state))
        with self.assertRaises(SK.Bad):
            SK.autoskill_apply(self.ctx({"token": self.token()}), 9)

    def test_deleted_character(self):
        self.state["base"]["lifecycle_state"] = "deleted"
        with self.assertRaises(SK.Refused):
            SK.autoskill_apply(self.ctx({"token": self.token()}), 9)


if __name__ == "__main__":
    unittest.main()
