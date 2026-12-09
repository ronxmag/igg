"""modules/_template_percent.py - E4 hand edits on the code-built maps (Atlantis 205, Wonderland 207, Medusa 200/204).

There a fixed number would undo the party scaling, so a hand edit is a percent per monster template and stat (hp, attack)
in public.monster_template_percent, applied by the game server after the map's curve (MonsterTemplatePercent.cs): HP when a
run builds its monsters, attack (the damage of every hit) at once. Medusa's HP comes from its rules (Monsters > Medusa
Island), so only attack there. The rows reload with the curves.
"""
from . import common, world as W
from .common import Bad, lit

TABLE = "monster_template_percent"
STATS = ("hp", "attack")


def available(ctx):
    return bool(W._q(ctx, "(SELECT to_jsonb(to_regclass('public.%s') IS NOT NULL))" % TABLE))


def rows(ctx, mid):
    """{(template, stat): percent} of one map ({} before the server update that adds the table)."""
    if not available(ctx):
        return {}
    got = W._q(ctx, "(SELECT coalesce(json_agg(json_build_array(template_key, stat, percent)), '[]') FROM public.%s WHERE map_id = %d)"
               % (TABLE, int(mid))) or []
    return {(t, s): float(p) for t, s, p in got}


def apply_to_dots(ctx, mid, dots):
    """Fold the percents into each dot's values (today and its base for the curve) and note them on the dot."""
    pct = rows(ctx, mid)
    for d in dots:
        hp, atk = pct.get((d["template"], "hp")), pct.get((d["template"], "attack"))
        if hp is None and atk is None:
            continue
        d["hand_pct"] = {"hp": hp, "attack": atk}
        for key in ("now", "base"):
            v = d.get(key) or {}
            if hp is not None and v.get("hp"):
                v["hp"] = max(1, int(round(v["hp"] * hp / 100)))
            if atk is not None and v.get("damage_pct") is not None:
                v["damage_pct"] = round(v["damage_pct"] * atk / 100, 4)
    return dots


def _parts(mid, template):
    return [(TABLE, "map_id = %d AND template_key = %s" % (int(mid), lit(template)), "stat")]


def version(ctx, mid, template):
    return W._version(ctx, _parts(mid, template))


def save(ctx, mid, kind, template, body, actor):
    from . import _staging as STG
    if not available(ctx):
        raise Bad("this game server is too old for hand edits on this map (it needs the update with per-monster percents)")
    if not isinstance(template, str) or not template.strip() or len(template) > 128:
        raise Bad("pick a monster")
    reset = bool(body.get("reset"))
    vals = {}
    if not reset:
        for s in STATS:
            v = (body.get("values") or {}).get(s)
            if v is None or v == "":
                continue
            try:
                v = round(float(v), 2)
            except (TypeError, ValueError):
                raise Bad("%s must be a percent from 10 to 500" % ("HP" if s == "hp" else "attack"))
            if not 10 <= v <= 500:
                raise Bad("%s must be a percent from 10 to 500" % ("HP" if s == "hp" else "attack"))
            vals[s] = v
        if kind == "medusa" and "hp" in vals:
            raise Bad("Medusa Island's HP is set on Monsters > Medusa Island (or by its HP curve); only attack can be hand-edited here")
        if not vals:
            raise Bad("give HP or attack a percent (or use Reset to curve)")
    where = "map_id = %d AND template_key = %s" % (int(mid), lit(template))
    stmts = [W._ver_guard(_parts(mid, template), body.get("version"), "the hand edit of this monster"),
             "DELETE FROM public.%s WHERE %s" % (TABLE, where)]
    tag = lit(("hand:" + str(actor))[:64])
    for s, v in vals.items():
        stmts.append("INSERT INTO public.%s (map_id, template_key, stat, percent, note, updated_by) VALUES (%d, %s, %s, %s, %s, %s)"
                     % (TABLE, int(mid), lit(template), lit(s), v, lit("hand edit (monster stats & curve)"), tag))
    name = body.get("name") or template
    act = ("reset to curve: %s" % name) if reset else "hand edit: %s: %s" % (name, ", ".join(
        "%s %g%%" % ("HP" if s == "hp" else "attack", v) for s, v in vals.items()))
    r = W._write(ctx, [common.scope(TABLE, where)], act, stmts, [TABLE + ".*"], applies="hot_reload", target="monster hand edits")
    ch = r.get("change") or {}
    r["reload"] = STG._monster_reload(ctx.app, {"tables": ["monster_curves"], "id": ch.get("id") or "hand",   # reloads with the curves
                                                 "change_id": ch.get("id"), "action": act, "actor": str(actor)})
    return r
