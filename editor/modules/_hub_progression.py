"""modules/_hub_progression.py - the Map hub's "Progression" table (the admin B5, 8 Dec 2026).

Adds the map layer "progression" to GET /api/m/hub/map/<mid>: this map's monster types with their actual numbers
(modules/_monster_stats.py, cached) next to the previous and next map of the game's progression (same section, the
Monsters page's order), and per rank the median of each map so a type can be compared with the maps around it.
Front end: static/modules/hub-parts/progression.js. Read-only.
"""
from . import hub, _monster_stats as MS

KEEP = ("template", "name", "rank", "pet", "magic", "level", "level_shown", "count", "hp", "physical_attack", "magic_attack",
        "physical_defense", "magic_defense", "hit", "dodge", "critical", "critical_resistance", "exp", "talent", "pet_exp",
        "fixed", "curved", "difficulty", "damage_pct")


def types_of(rows):
    """One entry per monster type (and Medusa difficulty): the values of its most common level, plus its level range."""
    by = {}
    for r in rows:
        by.setdefault((r["template"], r.get("difficulty")), []).append(r)
    out = []
    for (_, _), rs in by.items():
        main = max(rs, key=lambda x: (x["count"], x["level"]))
        t = {k: main.get(k) for k in KEEP if main.get(k) is not None}
        lv = sorted(x["level"] for x in rs)
        t.update(level_min=lv[0], level_max=lv[-1], count=sum(x["count"] for x in rs))
        out.append(t)
    return sorted(out, key=lambda x: (x["level"], x["name"]))


def _side(d, m):
    if not m:
        return None
    rows = [r for r in d["rows"] if r["map"] == m["id"]]
    return {"id": m["id"], "name": m["name"], "level_min": m["level_min"], "level_max": m["level_max"],
            "level_median": m["level_median"], "kind": m["kind"], "summary": MS.rank_summary(rows), "types": types_of(rows)}


def progression_for(d, mid):
    maps = d["maps"]
    me = next((m for m in maps if m["id"] == int(mid)), None)
    if me is None:
        return None
    prev, nxt = MS.neighbours(maps, mid)
    return {"this": _side(d, me), "prev": _side(d, prev), "next": _side(d, nxt), "section": me["section_title"],
            "rates": d["rates"], "scenario": d["scenario"].get(me["kind"])}


@hub.layer("progression")
def layer(ctx, mid, base):
    return progression_for(MS.stats(ctx), mid)
