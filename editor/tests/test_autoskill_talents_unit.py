"""AUTOSKILL-TALENTS (the admin 27 Nov as1): "Auto-skill (best for class)" also spends talent points on a best-for-class
build. Pure tests (no database) over the real published talents (fixtures/autoskill_content.json, revision AEC094E6...):
the rule (modules/_autoskill_talents.py), the combined plan and apply (modules/skills.py), and the golden vectors the
game server's /autoskill replays (fixtures/autoskill_talent_vectors.json; ProtocolCheck AutoskillRuleChecks)."""
import copy
import json
import os
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
from modules import skills as SK  # noqa: E402
from modules import _autoskill_talents as AT  # noqa: E402
from modules import _character_identity as CI  # noqa: E402
from modules.skills_data import build_autoskill_talents as BUILD  # noqa: E402

with open(os.path.join(HERE, "fixtures", "autoskill_content.json"), encoding="utf-8") as f:
    CONTENT = json.load(f)
for _s in CONTENT["skills"]:
    _s["classes"] = [int(x) for x in _s["classes"]]
with open(os.path.join(HERE, "fixtures", "autoskill_talent_vectors.json"), encoding="utf-8") as f:
    VECTORS = json.load(f)


def tal(prof):
    return SK.real_talents(CONTENT, prof)


def state(prof, level, points, ranks=None, camp=1, skills=()):
    return {"base": {"id": 9, "name": "Tester", "profession": prof, "camp": camp, "level": level, "SkillPoint": points,
                     "lifecycle_state": "active"},
            "skills": [{"skill_id": i, "skill_level": 1, "source": "gwadmin-web"} for i in skills],
            "talents": [{"talent_id": k, "rank": v} for k, v in (ranks or {}).items()]}


class Rule(unittest.TestCase):
    def test_every_class_effect_has_a_weight(self):
        for prof in range(4):
            w = AT.rule()["classes"][str(prof)]["weights"]
            for t in tal(prof):
                self.assertGreater(w.get(t["effect"], 0), 0, (prof, t["name"], t["effect"]))

    def test_never_exceeds_points_cap_or_level(self):
        for prof in range(4):
            for lv in (1, 10, 40, 80, 120, 140, 200):
                for pts in (0, 7, 500, 20000, 10 ** 9):
                    with self.subTest(prof=prof, level=lv, points=pts):
                        p = AT.plan(prof, lv, pts, 1, tal(prof), {})
                        self.assertLessEqual(p["spent"], pts)
                        self.assertEqual(p["spent"] + p["left"], pts)
                        cost = 0
                        for t in tal(prof):
                            rk = p["ranks"][t["id"]]
                            self.assertLessEqual(rk, AT.rule()["client_cap"])
                            if rk:
                                self.assertGreaterEqual(lv, SK.talent_required_level(rk - 1))
                            cost += sum(CI.talent_cost(k, 1) for k in range(rk))
                        self.assertEqual(cost, p["spent"])
                        # nothing affordable and allowed is left over
                        for t in tal(prof):
                            rk = p["ranks"][t["id"]]
                            if rk < AT.rule()["client_cap"] and lv >= SK.talent_required_level(rk):
                                self.assertGreater(CI.talent_cost(rk, 1), p["left"], t["name"])

    def test_level_200_with_enough_points_maxes_every_talent_at_100(self):
        for prof in range(4):
            p = AT.plan(prof, 200, 10 ** 9, 1, tal(prof), {})
            self.assertEqual(AT.rule()["client_cap"], 100)                 # lead 27 Nov: the real cap
            self.assertEqual(set(p["ranks"].values()), {100})
            self.assertEqual(p["spent"], len(tal(prof)) * SK.TALENT_TABLE[100]["total_cost"])

    def test_priorities_show(self):
        # the class's top effect gets the most ranks; the lowest-weight effects the fewest
        for prof, top in ((0, "PhyDamage"), (1, "PhyDamage"), (2, "Cure"), (3, "MagicDamage")):
            p = AT.plan(prof, 140, 50000, 1, tal(prof), {})
            best = max(tal(prof), key=lambda t: p["ranks"][t["id"]])
            self.assertEqual(best["effect"], top, prof)

    def test_never_lowers_and_stops_at_the_level_rank(self):
        # a GM-given rank above what the level allows is kept; nothing is ever lowered
        ranks = {t["id"]: 0 for t in tal(3)}
        first = tal(3)[0]["id"]
        ranks[first] = 85                                   # rank 85 needs Lv 151; this character is Lv 140
        p = AT.plan(3, 140, 10 ** 9, 1, tal(3), ranks)
        self.assertEqual(p["ranks"][first], 85)
        self.assertTrue(all(p["ranks"][i] >= r for i, r in ranks.items()))
        self.assertNotIn(first, [c["id"] for c in p["changes"]])
        self.assertTrue(all(r == 60 for i, r in p["ranks"].items() if i != first))   # Lv 140 reaches rank 60

    def test_level_minimums_above_60(self):
        # TalentProgression: rank 61 needs Lv 141 ... rank 100 needs Lv 160 (each rank's minimum is respected)
        for lv in (141, 150, 159, 160):
            top = max(r for r in range(101) if r == 0 or SK.talent_required_level(r - 1) <= lv)
            self.assertGreater(top, 60)
            p = AT.plan(0, lv, 10 ** 9, 1, tal(0), {})
            self.assertEqual(set(p["ranks"].values()), {top}, lv)

    def test_champion_never_gets_talent_68(self):
        p = AT.plan(1, 200, 10 ** 9, 1, tal(1), {68: 3})
        self.assertNotIn(68, p["ranks"])
        self.assertEqual(len(p["ranks"]), 18)

    def test_rated_price(self):
        p1 = AT.plan(0, 200, 10 ** 9, 1, tal(0), {})
        p2 = AT.plan(0, 200, 10 ** 9, "1.25", tal(0), {})
        self.assertEqual(p2["spent"], len(tal(0)) * sum(CI.talent_cost(k, "1.25") for k in range(100)))
        self.assertGreater(p2["spent"], p1["spent"])

    def test_prefix_and_total_rank_are_honoured(self):
        t = copy.deepcopy(tal(0))
        t[5]["prefix"], t[5]["prefix_rank"] = t[0]["id"], 5        # Dueling needs Healthy 5
        t[6]["total_rank"] = 10 ** 6                               # Phalanx can never open
        p = AT.plan(0, 200, 300, 1, t, {})
        self.assertEqual(p["ranks"][t[6]["id"]], 0)
        if p["ranks"][t[5]["id"]]:
            self.assertGreaterEqual(p["ranks"][t[0]["id"]], 5)

    def test_weight_zero_is_never_bought(self):
        r = copy.deepcopy(AT.rule())
        r["classes"]["3"]["weights"]["MaxMP"] = 0
        p = AT.plan(3, 200, 10 ** 9, 1, tal(3), {}, r)
        for t in tal(3):
            self.assertEqual(p["ranks"][t["id"]] == 0, t["effect"] == "MaxMP", t["name"])

    def test_second_run_changes_nothing(self):
        p = AT.plan(2, 120, 30000, 1, tal(2), {})
        q = AT.plan(2, 120, p["left"], 1, tal(2), p["ranks"])
        self.assertEqual(q["changes"], [])


class GoldenVectors(unittest.TestCase):
    def test_files_are_up_to_date(self):
        for path, text in BUILD.outputs().items():
            with open(path, encoding="utf-8") as f:
                self.assertEqual(f.read(), text, "%s is stale: run python3 -I editor/modules/skills_data/build_autoskill_talents.py" % path)

    def test_talent_vectors_replay(self):
        self.assertGreater(len(VECTORS["talent_cases"]), 400)
        for v in VECTORS["talent_cases"]:
            p = AT.plan(v["profession"], v["level"], v["points"], v["rate"], tal(v["profession"]),
                        {int(k): r for k, r in v["ranks"].items()})
            self.assertEqual(({str(k): r for k, r in p["ranks"].items()}, p["spent"], p["left"]),
                             (v["expect"]["ranks"], v["expect"]["spent"], v["expect"]["left"]))

    def test_load_order_is_the_servers(self):
        self.assertEqual(VECTORS["talent_order"]["1"], SK.CHAMPION_TALENTS)


class Combined(unittest.TestCase):
    def setUp(self):
        self.saved = (SK.content, SK.char_state, SK.common.stage_point, SK.common.online_info, SK._talent_rate)
        self.state = state(3, 100, 9000, skills=[500, 3060])
        SK.content = lambda ctx: CONTENT
        SK.char_state = lambda ctx, cid: self.state
        SK.common.stage_point = lambda *a, **k: None
        SK.common.online_info = lambda app, cid: {"online": False}
        SK._talent_rate = lambda ctx: 1.0

    def tearDown(self):
        SK.content, SK.char_state, SK.common.stage_point, SK.common.online_info, SK._talent_rate = self.saved

    def ctx(self, body, now=None):
        test = self

        class Ctx:
            app = None

            def __init__(self):
                self.body = body
                self.writes = []

            def char_write(self, cid, action, build, fields=()):
                b = dict(test.state["base"], fighter_job_lv=test.state["base"]["level"])
                n = now or {"character_base": [b], "character_skills": test.state["skills"],
                            "character_talents": test.state["talents"]}
                self.writes.append((action, build(n), fields))
                return {"ok": True}
        return Ctx()

    def token(self):
        return SK.autoskill_plan(CONTENT, self.state, 1)["token"]

    def test_preview_shows_skills_and_talents(self):
        p = SK.autoskill_plan(CONTENT, self.state, 1)
        self.assertTrue(p["changes"])
        self.assertTrue(p["talents"]["changes"])
        self.assertEqual(p["talents"]["points"], 9000)
        self.assertLessEqual(p["talents"]["spent"], 9000)
        self.assertEqual(p["natural_new"], [])

    def test_apply_writes_skills_talents_and_points_in_one_change(self):
        c = self.ctx({"token": self.token()})
        r = SK.autoskill_apply(c, 9)
        action, sql, fields = c.writes[0]
        self.assertEqual(fields, ["character_skills.*", "character_talents.*", "character_base.SkillPoint"])
        self.assertIn("talents: ", action)
        tal_sql = [s for s in sql if "character_talents" in s]
        self.assertEqual(len(tal_sql), len(r["talents"]["changes"]))
        self.assertTrue(all("outbox_revision" not in s for s in sql))
        self.assertEqual(sql[-1], 'UPDATE character_base SET "SkillPoint" = %d WHERE "id" = 9' % r["talents"]["left"])

    def test_talents_only(self):
        # skills already best: the talent half still applies (no "already has the best skills" refusal)
        p = SK.autoskill_plan(CONTENT, self.state, 1)
        gone = {i for ch in p["changes"] for i in ch["from_ids"]}
        ids = [int(r["skill_id"]) for r in self.state["skills"] if int(r["skill_id"]) not in gone] + [ch["to"]["id"] for ch in p["changes"]]
        self.state = state(3, 100, 9000, skills=ids)
        c = self.ctx({"token": self.token()})
        SK.autoskill_apply(c, 9)
        self.assertEqual(c.writes[0][2], ["character_talents.*", "character_base.SkillPoint"])

    def test_nothing_left_to_buy(self):
        self.state = state(3, 1, 0, skills=[])
        p = SK.autoskill_plan(CONTENT, self.state, 1)
        gone = {i for ch in p["changes"] for i in ch["from_ids"]}
        self.state = state(3, 1, 0, skills=[ch["to"]["id"] for ch in p["changes"] if ch["to"]["id"] not in gone])
        with self.assertRaises(SK.Bad):
            SK.autoskill_apply(self.ctx({"token": self.token()}), 9)

    def test_points_changed_inside_the_transaction(self):
        b = dict(self.state["base"], fighter_job_lv=100, SkillPoint=8000)
        now = {"character_base": [b], "character_skills": self.state["skills"], "character_talents": self.state["talents"]}
        with self.assertRaises(SK.common.Conflict):
            SK.autoskill_apply(self.ctx({"token": self.token()}, now), 9)

    def test_ranks_changed_inside_the_transaction(self):
        b = dict(self.state["base"], fighter_job_lv=100)
        now = {"character_base": [b], "character_skills": self.state["skills"],
               "character_talents": [{"talent_id": 100, "rank": 3}]}
        with self.assertRaises(SK.common.Conflict):
            SK.autoskill_apply(self.ctx({"token": self.token()}, now), 9)

    def test_rate_is_part_of_the_token(self):
        self.assertNotEqual(SK.autoskill_plan(CONTENT, self.state, 1)["token"], SK.autoskill_plan(CONTENT, self.state, 1.25)["token"])
        self.assertEqual(SK.autoskill_plan(CONTENT, self.state, 1)["token"], SK.autoskill_plan(CONTENT, self.state, 1.0)["token"])


if __name__ == "__main__":
    unittest.main()
