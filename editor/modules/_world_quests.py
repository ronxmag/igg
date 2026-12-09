"""modules/_world_quests.py - Quest reward overrides (World > Quest rewards).

Moved out of modules/world.py unchanged (editor overhaul, Phase 1) so separate owners never edit the same file. The
routes stay on the World module (same URLs: /api/m/world/...). Helpers are read through `W.` at call time, so tests
that replace W._q / W._write still reach this code. world.py imports this file at its end and re-exports its names.
"""
import json
import math
import re
import struct

from . import common, world as W
from .common import Bad, Refused, NotFound, lit, ident


# =========================================================================== quest reward overrides
def _quest_parts(qid):
    return [("quest_reward_values", "quest_id = %d" % qid, "quest_id"),
            ("quest_reward_slots", "quest_id = %d" % qid, "slot_index")]


@W.M.get("quests")
def quests(ctx):
    return W._q(ctx, """json_build_object(
        'values', (SELECT coalesce(json_agg(to_jsonb(v) ORDER BY quest_id), '[]') FROM quest_reward_values v),
        'slots', (SELECT coalesce(json_agg(to_jsonb(s) ORDER BY quest_id, slot_index), '[]') FROM quest_reward_slots s),
        'problems', '[]'::json)""")


@W.M.get(r"quest/(\d+)")
def quest_one(ctx, qid):
    qid = W._int(qid, 0, W.INT_MAX, "quest")
    d = W._q(ctx, """json_build_object(
        'values', (SELECT to_jsonb(v) FROM quest_reward_values v WHERE quest_id = %d),
        'slots', (SELECT coalesce(json_agg(to_jsonb(s) ORDER BY slot_index), '[]') FROM quest_reward_slots s WHERE quest_id = %d))"""
           % (qid, qid))
    d["version"] = W._version(ctx, _quest_parts(qid))
    d["editable"] = qid > 0
    if qid == 0:
        d["why"] = "quest 0 cannot be overridden: the reward tables need a quest id above 0 (QuestRewardContentSnapshot)"
    try:
        e = ctx.catalog.entry("quest", qid)
        d["quest"] = {k: e.get(k) for k in ("id", "title", "rewards", "min_level", "max_level", "giver_name", "giver_map_name", "camp")}
    except NotFound:
        d["quest"] = None
    return d


@W.M.post("quest/save")
def quest_save(ctx):
    """POST {quest_id, version, values: {experience, talent_points, silver, gold} | null, slots: [{item_id, item_quality,
    item_grade, attributes}]} - null values / an empty slot list = the quest pays what it shipped with."""
    b = ctx.body
    qid = W._int(b.get("quest_id"), 1, W.INT_MAX, "quest")
    try:
        title = ctx.catalog.entry("quest", qid).get("title") or "quest %d" % qid
    except NotFound:
        raise Bad("quest %d is not in the Origin client's quest list" % qid)
    v = b.get("values")
    vals = None
    if v is not None:
        vals = {"quest_id": qid}
        for c, lab in (("experience", "EXP"), ("talent_points", "talent points"), ("silver", "Silver"), ("gold", "Gold")):
            vals[c] = W._int(v.get(c, 0), 0, W.INT_MAX, lab)
    slots = []
    for i, s in enumerate(b.get("slots") or []):
        if i >= W.QUEST_SLOTS:
            raise Bad("a quest reward menu has at most %d slots" % W.QUEST_SLOTS)
        pid, _ = W._item(ctx, s.get("item_id"), "reward %d item" % (i + 1))
        row = {"quest_id": qid, "slot_index": i, "item_id": pid}
        row.update(W._grant(ctx, s, "reward %d" % (i + 1)))
        slots.append(row)
    parts = _quest_parts(qid)
    stmts = [W._ver_guard(parts, b.get("version"), "the rewards of quest %d" % qid),
             "DELETE FROM quest_reward_values WHERE quest_id = %d" % qid, "DELETE FROM quest_reward_slots WHERE quest_id = %d" % qid]
    if vals:
        stmts.append(common.insert_sql("quest_reward_values", vals))
    stmts += [common.insert_sql("quest_reward_slots", s) for s in slots]
    what = []
    what.append(("EXP %(experience)s, TP %(talent_points)s, Silver %(silver)s, Gold %(gold)s" % vals) if vals else "default payout")
    what.append(("%d reward items" % len(slots)) if slots else "default reward items")
    return W._write(ctx, [common.scope(t_, w_) for t_, w_, _ in parts], "quest %d %s: %s" % (qid, W._sqltext(title), "; ".join(what)),
                  stmts, ["quest_reward_values.*", "quest_reward_slots.*"], guard=["quests"], target="quest %d" % qid)
