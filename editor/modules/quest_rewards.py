"""modules/quest_rewards.py - Quests & rewards > Quest rewards (editor overhaul, Phase 2).

Every quest the game server offers (its own roster: skills_data/quest_rules.json, built from StarterQuestChain.cs) in
one sortable table: who gives it, where, its levels and what it pays (the server's base values, or the editor's
override, marked), with the reward items. Names and texts come from the client catalogue. Quests the client lists but
the server does not offer are flagged. Editing one quest opens the existing quest editor (World > Quest rewards, routes
in _world_quests.py), so there is one save path.
At hand-in (GameClientHandler.Quests.cs) the server multiplies talent points by tp.quest, Silver by money.quest_silver,
Gold by money.quest_gold, and EXP by the quest appraisal bonus and then exp.quest.
"""
from . import common, world as W
from . import maxer as MX

M = common.module(
    "quest_rewards", "Quest rewards", icon={"sprite": 604}, order=29, status="ready", needs_character=False, parent="quests",
    description="Every quest with what it pays (EXP, talent points, Silver, Gold, items, titles). Filter by map, level, "
                "giver or reward item; open one to change its rewards.")

CAMP = {0: "Sparta", 1: "Athens", 2: "Both"}
MONEY_KEYS = (("Exp", "exp"), ("TP", "tp"), ("Silver", "silver"), ("Gold", "gold"), ("Contribution", "contribution"),
              ("Guild Fund", "guild_fund"), ("Guild Gold", "guild_gold"))


def _num(v):
    try:
        return int(str(v).replace(",", ""))
    except (TypeError, ValueError):
        return None


@M.get("table")
def table(ctx):
    quests = ctx.catalog.file("quests") or {}
    rows = quests.values() if isinstance(quests, dict) else quests
    over = W._q(ctx, """json_build_object(
        'values', (SELECT coalesce(json_object_agg(quest_id, json_build_array(experience, talent_points, silver, gold)), '{}')
                   FROM quest_reward_values),
        'slots', (SELECT coalesce(json_object_agg(quest_id, s), '{}') FROM (SELECT quest_id, json_agg(json_build_array(item_id,
                  item_quality, item_grade) ORDER BY slot_index) s FROM quest_reward_slots GROUP BY quest_id) x))""") or {}
    rd = MX.quest_reward_data()
    from . import skills as SK
    server = (SK.quest_rules() or {}).get("quests") or {}
    rates = W._q(ctx, "(SELECT coalesce(json_object_agg(rate_key, value), '{}') FROM server_rates WHERE rate_key IN "
                 "('exp.quest', 'tp.quest', 'money.quest_silver', 'money.quest_gold'))") or {}
    stock_items = rd.get("items") or {}
    titles = rd.get("titles") or {}
    cmaps = ctx.catalog.file("maps") or {}
    out = []
    for q in rows:
        qid = q.get("id")
        if qid is None:
            continue
        rw = q.get("rewards") or {}
        srv = server.get(str(qid))
        gmap = srv.get("giver_map") if srv and srv.get("giver_map") is not None and srv.get("giver_map") >= 0 else q.get("giver_map")
        if srv:          # the server's own base values win over the client text
            base = {k: srv.get(k) for k in ("exp", "tp", "silver", "gold") if srv.get(k)}
            base.update({k2: _num(rw.get(k1)) for k1, k2 in MONEY_KEYS[4:] if rw.get(k1) not in (None, "")})
        else:
            base = {k2: _num(rw.get(k1)) for k1, k2 in MONEY_KEYS if rw.get(k1) not in (None, "")}
        ov = (over.get("values") or {}).get(str(qid))
        slots = (over.get("slots") or {}).get(str(qid))
        pays = dict(base)
        if ov:
            pays.update({"exp": ov[0], "tp": ov[1], "silver": ov[2], "gold": ov[3]})
        items = [s[0] for s in slots] if slots else [x["item"] for x in stock_items.get(str(qid)) or []]
        out.append({"id": qid, "title": q.get("title") or "quest %s" % qid, "giver": q.get("giver_name") or "",
                    "map": gmap, "map_name": ((cmaps.get(str(gmap)) or {}).get("name") if srv else None) or q.get("giver_map_name") or "",
                    "camp": q.get("camp"),
                    "pays": pays, "items": items,
                    "choice": len(items) > 1, "title_reward": titles.get(str(qid)), "edited_values": bool(ov),
                    "edited_items": bool(slots), "editable": qid > 0, "server": bool(srv),
                    "min": (srv or {}).get("minlv", q.get("min_level")), "max": (srv or {}).get("maxlv", q.get("max_level"))})
    out.sort(key=lambda r: (r["min"] or 0, r["id"]))
    maps = sorted({(r["map"], r["map_name"]) for r in out if r["map"] is not None}, key=lambda x: (x[1], x[0]))
    r = {k: float(v) for k, v in rates.items()}
    note = ("Base amounts. At hand-in players get EXP x%s (and the quest appraisal bonus), talent points x%s, Silver x%s and "
            "Gold x%s (Server rates)." % tuple(("%g" % r.get(k, 1.0)) for k in ("exp.quest", "tp.quest", "money.quest_silver", "money.quest_gold")))
    return {"quests": out, "maps": [{"id": m, "name": n} for m, n in maps], "camps": CAMP, "note": note, "rates": r,
            "server_count": sum(1 for q in out if q["server"])}

