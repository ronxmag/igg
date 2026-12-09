#!/usr/bin/env python3
"""Unit test: PET-MAX (the admin 26 Nov) - any pet skill on any pet, multi-add, Auto-skill, Max this pet and calculator-driven
merges / rebirths in the edit fields (modules/pets.py, modules/_pet_max.py), with a fake database adapter.
  python3 -I tests/test_pet_max_unit.py
No database, no server: the merge tables fall back to the bundled client snapshot (catalog-origin/pet-alter.json), the
pet-skill library is the real catalog-origin/petskills.json, and ctx.char_write runs the build function and returns
its SQL. The live proof is the local editor against a rig copy (docs/evidence/pet-max/)."""
import copy
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
from modules import pets as P  # noqa: E402
from modules import _pet_max as PM  # noqa: E402
from modules import _pet_sim as PS  # noqa: E402
from modules.common import Bad, Refused  # noqa: E402

FAIL = []


def step(msg, ok, detail=""):
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)[:600]))
    if not ok:
        FAIL.append(msg)


with open(os.path.join(os.path.dirname(HERE), "catalog-origin", "petskills.json"), encoding="utf-8") as f:
    PETSKILLS = json.load(f)
APT = lambda lo, hi, glo, ghi: {"display_name": "x", "minimum_initial_savvy": lo, "maximum_initial_savvy": hi,  # noqa: E731
                                "minimum_total_growth": glo, "maximum_total_growth": ghi}
CAT = {"species": {"4": {"display_name": "Panda", "food_kind": 3, "lifetime_values": [600, 1000], "starter_skill_id": 2005,
                         "starter_skill_name": "Extraction I"},
                   "9": {"display_name": "Ghost", "food_kind": 2, "lifetime_values": [800], "starter_skill_id": 808,
                         "starter_skill_name": "Dark Vengeance I"}},
       "aptitudes": {"1": dict(APT(60, 80, "12", "16"), display_name="Weak"),
                     "16": dict(APT(4625, 5324, "75", "100"), display_name="Transcendent")},
       "hatch_steps": [{"aptitude": 1, "rank": "0.00", "outcome_order": 0, "revision": "R"}, {"aptitude": 1, "rank": "0.40", "outcome_order": 1, "revision": "R"},
                       {"aptitude": 16, "rank": "2.70", "outcome_order": 0, "revision": "R"}, {"aptitude": 16, "rank": "3.00", "outcome_order": 1, "revision": "R"},
                       {"aptitude": 16, "rank": "3.60", "outcome_order": 2, "revision": "R"}],
       "pet_settings": {"maximum_level": 120, "maximum_rebirth_count": 100, "maximum_rank": "655.35", "maximum_skill_count": 12,
                        "minimum_level": 1, "initial_savvy_policy_version": "project-v3"}, "pet_skill_ids": set()}


class PG:
    def json(self, q, timeout=None):
        if "pet_content_experience_steps" in q:
            return {"exp": {}, "rebirth": [{"n": 1, "level": 30}, {"n": 2, "level": 80}, {"n": 3, "level": 100}, {"n": 4, "level": 110}, {"n": 5, "level": 120}]}
        raise RuntimeError("relation does not exist (test)")


def stats():
    return [{"pet_id": 7, "stat_code": i + 1, "initial_savvy": "11.66" if i < 5 else "11.70", "added_savvy": "300",
             "base_growth_rate": "2.5", "growth_acceleration": "0", "revision": 1, "birth_initial_savvy": None, "rarity_added_savvy": None}
            for i in range(6)]


DUMP = {"character_base": [{"id": 5, "name": "Pethero", "fighter_job_lv": 100, "profession": 1, "pet_shed_capacity": 2}],
        "character_pets": [{"id": 7, "user_id": 5, "name": "Bao", "species_id": 4, "sex": 1, "aptitude": 1, "level": 120,
                            "experience": 0, "rank": "0.40", "completed_rebirths": 0, "rebirths_remaining": 3,
                            "completed_pet_merges": 0, "soul_contract_stage": 0, "current_energy": 100, "maximum_energy": 100,
                            "amity": 100, "satiety": 100, "remaining_lifetime": 1000, "available_stat_points": 0,
                            "growth_revealed": False, "bound": False, "activity_state": "owned", "talent_mask": 0,
                            "opened_skill_slots": 3, "available_skill_slots": 3, "is_carried": True, "is_summoned": True,
                            "contributes_to_character": False, "initial_savvy_baseline_total": "70", "revision": 9}],
        "character_pet_stat_values": stats(),
        "character_pet_skills": [{"pet_id": 7, "skill_id": 2005, "slot_index": 0, "skill_rank": 1, "skill_experience": 0, "is_active": True, "revision": 0}],
        "sealed_pet_items": [], "character_items": []}


class RB:
    allow_force = False

    def __init__(self):
        self.pg = PG()
        self._cat = CAT

    def cat(self):
        return self._cat

    def client(self):
        return {"petskills": PETSKILLS, "pets": {}}

    def dump(self, cid):
        return copy.deepcopy(DUMP)


class Ctx:
    def __init__(self, body=None):
        self.rb = RB()
        self.body = body or {}
        self.written = None

    def need_rb(self):
        return self.rb

    def char_write(self, cid, label, build, fields=None, expected=None, applies=None):
        d = self.rb.dump(cid)
        lab = label(d) if callable(label) else label
        self.written = {"label": lab, "sql": build(copy.deepcopy(d))}
        return {"ok": True, "label": lab}


def call(fn, *a, body=None):
    c = Ctx(body)
    return fn(c, *a), c


def err(fn, *a, body=None):
    try:
        call(fn, *a, body=body)
    except (Bad, Refused) as e:
        return str(e)
    return None


P._SIM.clear(), P._SK.clear(), P._STEPS.clear()
rb = RB()
lib = P.skill_library(rb)
c = P.sim_content(rb)

# ---- the skill library: effect lines and sources; no refusal sentinel
step("Guard I effect line from Pet_Skill.xml", lib["skills"][1205]["effect_text"] == "Increases Damage Absorption by %Values%", lib["skills"][1205]["effect_text"])
step("Dark Vengeance comes from the Ghost (its starter)", "Ghost" in (lib["skills"][808]["source"] or ""), lib["skills"][808]["source"])
step("no family is marked refused-for-every-pet any more", all(f["species"] != [0] for f in lib["families"].values()))

# ---- PET-ANY-SKILL: another species' skill on a Panda, no force
w, cx = call(P.pet_skill, 5, body={"pet": 7, "revision": 9, "action": "set", "skill": 808})
sql = "\n".join(cx.written["sql"])
step("Dark Vengeance I (Ghost) learned on a Panda without force, with a neutral note",
     "VALUES (7, 808, 1, 1, 0, true, 0)" in sql and "comes from" in cx.written["label"], (sql[:300], cx.written["label"]))

# ---- multi-add
w, cx = call(P.pet_skill, 5, body={"pet": 7, "revision": 9, "action": "set", "skills": [808, 1205]})
sql = "\n".join(cx.written["sql"])
step("multi-add: two skills into cells 2 and 3 in one write", "VALUES (7, 808, 1, 1" in sql and "VALUES (7, 1205, 2, 1" in sql, sql[:400])
step("multi-add refuses two tiers of one family", "same family" in (err(P.pet_skill, 5, body={"pet": 7, "action": "set", "skills": [1205, 1206]}) or ""))
step("multi-add refuses more skills than free cells", "opened skill cells are used" in (err(P.pet_skill, 5, body={"pet": 7, "action": "set", "skills": [808, 1205, 400]}) or ""))
w, cx = call(P.pet_skill, 5, body={"pet": 7, "revision": 9, "action": "set", "skills": [2018, 808]})
sql = "\n".join(cx.written["sql"])
step("multi-add upgrades a family the pet has in its own cell", "DELETE FROM character_pet_skills WHERE pet_id = 7 AND skill_id = 2005" in sql
     and "VALUES (7, 2018, 0, 2, 0, true, 1)" in sql and "VALUES (7, 808, 1, 1" in sql, sql[:500])

# ---- Auto-skill
books = c.get("books") or {}
picks, chans = PM.auto_skills(lib, books, 65535, 1, 12)
types = [x["type"] for x in picks]
step("auto-skill: 12 picks, 12 different families", len(picks) == 12 and len(set(types)) == 12, picks)
step("auto-skill: no pet-savvy family (effects 43-48 do nothing for the owner)", not any(x["type"] in (430, 440, 450, 460, 470, 480) for x in picks))
step("auto-skill: physical class starts with physical damage %, magic class with magic damage %",
     picks[0]["channel"] == "physical_damage_bonus" and PM.auto_skills(lib, books, 65535, 3, 12)[0][0]["channel"] == "magic_damage_bonus")
step("auto-skill: each pick is its family's top tier", all(x["tier"] == max(int(t) for t in lib["families"][x["type"]]["tiers"]) for x in picks))
step("auto-skill: the strongest family of a channel wins (max HP: Resolute Physique)",
     any(x["channel"] == "max_hp" and x["family"] == "Resolute Physique" for x in picks), [(x["channel"], x["family"]) for x in picks])
w, cx = call(P.pet_skill, 5, body={"pet": 7, "revision": 9, "action": "auto"})
sql = "\n".join(cx.written["sql"])
step("auto action fills the 3 opened cells only", sql.count("INSERT INTO character_pet_skills") == 3 and "DELETE FROM character_pet_skills WHERE pet_id = 7" in sql, sql[:300])

# ---- Max plan (pure)
top = P.aptitude_info(rb)[16]
psp = PM.best_partner_species(c, [4, 9])
t = PM.max_plan(c, top, ["2.70", "3.00", "3.60"], {"lifetime_values": [600, 1000]}, psp)
step("max (twin): rank at the cap 655.35, 100 rebirths, acceleration 20.00 per stat", t["rank"] == "655.35" and t["rebirths"] == 100 and t["accel"] == ["20.00"] * 6, t)
step("max (twin): growth = the top bracket 100.00 split evenly", sum(PS.h(g) for g in t["growth"]) == 10000 and t["growth"][0] == "16.67", t["growth"])
step("max (twin): Basic = hatch 5324 + merges x 6 x 7.80 (the per-merge ceiling)",
     sum(PS.h(b) for b in t["basic"]) == 532400 + t["merges"] * 6 * 780, (t["basic"], t["merges"]))
step("max: the default merge count is the smallest that reaches the rank cap", PM.max_plan(c, top, ["3.60"], {}, psp, t["merges"] - 1)["rank"] != "655.35")
t5 = PM.max_plan(c, top, ["3.60"], {}, psp, 5)
step("max: an explicit merge count is used exactly", t5["merges"] == 5 and t5["rank"] != "655.35", t5["merges"])

# ---- Max route
r, cx = call(P.pet_max, 5, body={"pet": 7, "dry": True, "autoskill": True})
step("max dry: plan, 12 auto-skill picks, the legal pet checks say ok", r["plan"]["aptitude"] == 16 and len(r["autoskill"]) == 12
     and [x["level"] for x in r["legal"]["checks"]] == ["ok"], r["legal"]["checks"])
r, cx = call(P.pet_max, 5, body={"pet": 7, "revision": 9, "autoskill": True})
sql = "\n".join(cx.written["sql"])
step("max write: aptitude 16, talents 31, growth revealed, contract 6, 12/12 cells, best hatch evidence",
     all(x in sql for x in ("aptitude = 16", "talent_mask = 31", "growth_revealed = true", "soul_contract_stage = 6",
                            "opened_skill_slots = 12", "available_skill_slots = 12", "birth_rank = 3.60", "hatch_rank_outcome_order = 2",
                            "rank = 655.35", "completed_rebirths = 100", "rebirths_remaining = 0")), sql[:900])
step("max write: the trigger bypass is switched back and the savvy aggregate asserted",
     "SET LOCAL session_replication_role = origin" in sql and "assert_character_pet_basic_savvy_aggregate(7)" in sql)
step("max write: 12 auto-skill rows and the canonical guard", sql.count("INSERT INTO character_pet_skills") == 12 and "$gwp$" in sql)
DUMP["character_pets"][0]["contributes_to_character"] = True
step("max refuses a pet merged into its owner", "merged into the character" in (err(P.pet_max, 5, body={"pet": 7}) or ""))
DUMP["character_pets"][0]["contributes_to_character"] = False

# ---- calculator-driven merges / rebirths in the edit fields
r, cx = call(P.pet_edit, 5, body={"pet": 7, "revision": 9, "fields": {"completed_pet_merges": 3}})
sql = "\n".join(cx.written["sql"])
step("edit: +3 merges run through the calculator (Basic and rank move, counter set)",
     "UPDATE character_pet_stat_values SET initial_savvy" in sql and "rank = " in sql and "\"completed_pet_merges\" = 3" in sql
     and "merge(s) by the calculator" in cx.written["label"], (sql[:600], cx.written["label"]))
step("edit: rebirths without a Soul Contract are refused", "Soul Contract" in (err(P.pet_edit, 5, body={"pet": 7, "fields": {"completed_rebirths": 2}}) or ""))
r, cx = call(P.pet_edit, 5, body={"pet": 7, "revision": 9, "fields": {"completed_rebirths": 2, "soul_contract_stage": 1}})
sql = "\n".join(cx.written["sql"])
step("edit: +2 rebirths: acceleration 0.22 (middle roll x 2), attempts left 3 -> 1",
     "growth_acceleration = 0.22" in sql and "rebirths_remaining = 1" in sql, sql[:700])
r, cx = call(P.pet_edit, 5, body={"pet": 7, "revision": 9, "simulate": False, "fields": {"completed_pet_merges": 3}})
sql = "\n".join(cx.written["sql"])
step("edit: simulate false changes only the counter", "initial_savvy" not in sql and "\"completed_pet_merges\" = 3" in sql, sql)
step("edit: merges together with a Basic edit are refused", "separately" in (err(P.pet_edit, 5, body={"pet": 7, "fields": {"completed_pet_merges": 3, "savvy": {"1": "20"}}}) or ""))

print("all passed" if not FAIL else "%d FAILED" % len(FAIL))
sys.exit(1 if FAIL else 0)
