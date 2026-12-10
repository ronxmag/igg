"""modules/_autoskill_talents.py - AUTOSKILL-TALENTS (the admin 27 Nov, console as1): the talent half of
"Auto-skill (best for class)". Pure (no database): skills.autoskill_plan calls it, and the game server's /autoskill runs
the same rule (server/src/Godswar.Server/Application/Talents/AutoskillTalentPlanner.cs over AutoskillTalentRule.g.cs,
generated from skills_data/autoskill_talents.json by skills_data/build_autoskill_talents_cs.py). Both are held to the
same golden vectors (editor/tests/fixtures/autoskill_talent_vectors.json; editor test + ProtocolCheck).

The server's talent rules (sources):
  * rank 0..100 per talent (TalentProgression.RankCap). The rule stops at the rule file's client_cap = 100 (lead, 27 Nov:
    "the admin wants characters maxed"; the 1.5.12 client tooltip reads "Lv n/100", the Natural check allows 100, and the rig
    showed a rank-70 talent loading and a hand upgrade 70 -> 71 accepted). Older notes (skills.CLIENT_TALENT_CAP 60,
    POINTS-AUDIT CL1) said the client shows at most 60; the maxer still uses that;
  * a step rank -> rank + 1 costs TalentProgression.CalculateUpgradeCost (the stock price times cost.talent,
    truncated: _character_identity.talent_cost) and needs CalculateRequiredPlayerLevel(rank) (skills.talent_required_level)
    of character_base.fighter_job_lv (PostgresTalentUpgradeCommandExecutor checks both under the row lock);
  * only the class's own talents are loaded (Champions: 18 of the 19 class-1 talents, skills.CHAMPION_TALENTS);
  * prefix_id / required_prefix_rank / required_total_rank are all 0 in the published content (and in the client's
    Skill.ini), but are honoured here: a talent whose prefix needs rank n waits for it; required_total_rank counts the
    ranks of the class's loaded talents.
Never lowers a rank and never refunds a point: it only spends character_base.SkillPoint on top of what is there."""
import json
import os
from decimal import Decimal

from . import _character_identity as CI, skills as SK

RULE_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "skills_data", "autoskill_talents.json")
_RULE = {}


def rule():
    if "r" not in _RULE:
        with open(RULE_PATH, encoding="utf-8") as f:
            _RULE["r"] = json.load(f)
    return _RULE["r"]


def _micro(v):
    """An effect value as an exact integer of millionths (published values have at most 3 decimals)."""
    return int((Decimal(str(v)) * 1_000_000).to_integral_value())


def per_rank_values(r, profession, talents):
    """{talent id: integer value of one effective rank} = weight(effect) x (1000 x value // the class's largest value
    of that effect). Weight 0 (or an effect the rule does not name) = 0 = never bought."""
    weights = (r["classes"].get(str(int(profession))) or {}).get("weights") or {}
    top = {}
    for t in talents:
        top[t["effect"]] = max(top.get(t["effect"], 0), _micro(t["value"]))
    out = {}
    for t in talents:
        w = int(weights.get(t["effect"], 0))
        m = top.get(t["effect"], 0)
        out[int(t["id"])] = w * (1000 * _micro(t["value"]) // m) if w > 0 and m > 0 else 0
    return out


def effective_gain(rank):
    """Effective ranks one step rank -> rank + 1 adds (TalentProgression.CalculateEffectiveRankValue)."""
    return SK.talent_effective_rank(rank + 1) - SK.talent_effective_rank(rank)


def plan(profession, level, points, rate, talents, ranks, r=None):
    """The best-for-class build on top of `ranks` ({talent id: rank}) with `points` talent points.
    talents = the class's loaded talents in load order (skills.talents_for): [{id, name, effect, value, prefix,
    prefix_rank, total_rank}]. Returns {ranks: {id: rank} (every loaded talent), changes: [{id, name, from, to, cost}],
    spent, left, cap}. Deterministic: integer arithmetic only."""
    r = r or rule()
    cap = min(int(r["client_cap"]), SK.TALENT_RANK_CAP)
    level, left = int(level), max(0, int(points))
    values = per_rank_values(r, profession, talents)
    ids = [int(t["id"]) for t in talents]
    cur = {i: max(0, int(ranks.get(i, 0) or 0)) for i in ids}
    start = dict(cur)
    while True:
        best = None                                # (gain, cost, index)
        total = sum(cur.values())
        for idx, t in enumerate(talents):
            i = ids[idx]
            rk = cur[i]
            if values[i] <= 0 or rk >= cap or level < SK.talent_required_level(rk):
                continue
            pre, need = int(t.get("prefix") or 0), int(t.get("prefix_rank") or 0)
            if need > 0 and pre != i and cur.get(pre, 0) < need:
                continue
            if total < int(t.get("total_rank") or 0):
                continue
            cost = CI.talent_cost(rk, rate)
            if cost > left:
                continue
            gain = values[i] * effective_gain(rk)
            if best is None or _better(gain, cost, best[0], best[1]):
                best = (gain, cost, idx)
        if best is None:
            break
        i = ids[best[2]]
        cur[i] += 1
        left -= best[1]
    changes = [{"id": i, "name": t.get("name"), "from": start[i], "to": cur[i],
                "cost": sum(CI.talent_cost(k, rate) for k in range(start[i], cur[i]))}
               for i, t in zip(ids, talents) if cur[i] != start[i]]
    return {"ranks": cur, "changes": changes, "spent": max(0, int(points)) - left, "left": left, "cap": cap}


def _better(gain, cost, best_gain, best_cost):
    """gain/cost > best_gain/best_cost without division (a free step beats any paid one; equal = keep the first)."""
    if cost == 0 or best_cost == 0:
        return cost == 0 and best_cost != 0 or (cost == 0 and best_cost == 0 and gain > best_gain)
    return gain * best_cost > best_gain * cost
