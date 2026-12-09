"""modules/_hand_edits.py - hand edits on the monster workbench (MONSTERS-SPEC section 6, step E3).

A hand edit is a marked row of public.gm_monster_spawn_edits (one per spawn, updated_by "hand:<who>"). The game server
already treats an explicit spawn value as final (the curve never scales it), so a hand edit wins over the curve and
survives any change to it, by construction. "Reset to curve" deletes only those hand rows.

Rules (lead, 25 Nov):
  * a hand edit never touches a row another writer made (GM monsters page, b21/b22 HP rows, ...): those spawns are refused
    with the reason, so nothing is re-labelled;
  * W23 / W25 step rows are per-type attribute rows; a hand edit of ATTACK on such a type would hide the step switch, so
    attack is refused there (HP, defence and ratings are fine);
  * monsters added on GM monsters (gm_monster_spawns) take their values from that page: refused here.
When it applies: attack, defence and ratings within seconds (the reload hook re-reads the GM tables); HP when the map's
spawns are built, i.e. after a server restart (the server applies a spawn's HP edit to its spawn packet).
"""
import json

from . import common, world as W
from .common import Bad, lit

HAND = "hand:"
FIELDS = {"hp": "maximum_health", "physical_attack": "physical_attack", "magic_attack": "magic_attack",
          "physical_defense": "physical_defense", "magic_defense": "magic_defense", "hit": "hit", "dodge": "dodge",
          "critical": "critical", "critical_resistance": "critical_resistance"}
ATTACK = ("physical_attack", "magic_attack")
WORDS = {"hp": "HP", "physical_attack": "phys. attack", "magic_attack": "magic attack", "physical_defense": "phys. defence",
         "magic_defense": "magic defence", "hit": "hit", "dodge": "dodge", "critical": "crit", "critical_resistance": "crit resistance"}
MAX_INT = 2147483647
MAX_SPAWNS = 2000


def _writer(by):
    from . import curves as C          # plain words for who made a row (curves.WRITER_TEXT)
    return C.writer_text(by)


def _objects(objects):
    if not isinstance(objects, list) or not objects:
        raise Bad("pick the monsters to change")
    if len(objects) > MAX_SPAWNS:
        raise Bad("at most %d monsters in one hand edit" % MAX_SPAWNS)
    try:
        out = sorted({int(o) for o in objects})
    except (TypeError, ValueError):
        raise Bad("monster ids are numbers")
    if any(o < 0 or o > 2 ** 40 for o in out):
        raise Bad("a monster id is out of range")
    return out


def clean_values(values):
    """{field: int | None} -> {column: int | None}; None = follow the curve. At least one value."""
    if not isinstance(values, dict):
        raise Bad("values must be an object")
    out = {}
    for k, v in values.items():
        if k not in FIELDS:
            raise Bad("unknown value: %s" % k)
        if v is None or v == "":
            out[FIELDS[k]] = None
            continue
        try:
            n = int(v)
        except (TypeError, ValueError):
            raise Bad("%s must be a whole number" % k.replace("_", " "))
        lo = 1 if k == "hp" else 0
        if n < lo or n > MAX_INT:
            raise Bad("%s must be %d to %s" % (WORDS.get(k, k), lo, "{:,}".format(MAX_INT)))
        out[FIELDS[k]] = n
    if not any(v is not None for v in out.values()):
        raise Bad("give at least one value (or use Reset to curve)")
    return out


def _where(mid, objects):
    return "map_id = %d AND object_id = ANY(ARRAY[%s]::bigint[])" % (int(mid), ",".join(str(o) for o in objects))


def _parts(mid, objects):
    return [("gm_monster_spawn_edits", _where(mid, objects), "object_id")]


def version(ctx, mid, objects):
    return W._version(ctx, _parts(mid, _objects(objects)))


def check(ctx, mid, objects, spawns, columns, reset=False):
    """Refuse what a hand edit must not touch. spawns: curves.load_spawns(mid); returns the existing hand rows."""
    by_obj = {int(s["object"]): s for s in spawns}
    rows = W._q(ctx, "(SELECT coalesce(json_agg(to_jsonb(e)), '[]') FROM gm_monster_spawn_edits e WHERE %s)" % _where(mid, objects)) or []
    have = {int(r["object_id"]): r for r in rows}
    problems = []
    for o in objects:
        s = by_obj.get(o)
        if not s:
            problems.append("monster %d is not on this map" % o)
            continue
        if s["source"] != "published" and not reset and columns.get("maximum_health") is not None:
            problems.append("%s was added on GM monsters, so its HP is set there (attack, defence and ratings can be hand-edited "
                            "here)" % s["name"])
            continue
        r = have.get(o)
        if r and not str(r.get("updated_by") or "").startswith(HAND):
            problems.append("%s has its own values, set by %s" % (s["name"], _writer(r.get("updated_by"))))
            continue
        if not reset and s.get("passive") and any(c in columns and columns[c] is not None for c in ATTACK):
            problems.append("%s is a passive monster: it always hits for 1, so its attack cannot be hand-edited" % s["name"])
            continue
        if not reset and any(c in columns and columns[c] is not None for c in ATTACK):
            own = s["explicit"].get("physical_attack") or s["explicit"].get("magic_attack") or {}
            if own.get("kind") in ("step", "suggested"):
                problems.append("%s's attack comes from a Server rates switch (%s); a hand edit here would hide that switch "
                                "(defence and ratings can still be changed)" % (s["name"], own.get("text") or "an earlier change"))
    if problems:
        uniq = list(dict.fromkeys(problems))
        raise Bad("cannot hand-edit: " + "; ".join(uniq[:6]) + ("; and %d more" % (len(uniq) - 6) if len(uniq) > 6 else ""))
    return [r for r in rows if str(r.get("updated_by") or "").startswith(HAND)]


def statements(mid, objects, columns, actor, note):
    cols = list(FIELDS.values())
    vals = lambda: ", ".join("NULL" if columns.get(c) is None else str(int(columns[c])) for c in cols)   # noqa: E731
    by = lit((HAND + str(actor))[:64])
    note = lit((note or "hand edit (monster stats & curve)")[:200])
    out = []
    for o in objects:
        out.append("INSERT INTO public.gm_monster_spawn_edits (map_id, object_id, enabled, %s, note, updated_by) VALUES (%d, %d, true, %s, %s, %s) "
                   "ON CONFLICT (map_id, object_id) DO UPDATE SET %s, note = EXCLUDED.note, updated_by = EXCLUDED.updated_by, updated_at = now() "
                   "WHERE gm_monster_spawn_edits.updated_by LIKE 'hand:%%'"
                   % (", ".join(cols), int(mid), o, vals(), note, by,
                      # an empty value keeps a monster's existing hand value (Reset to curve clears them all)
                      ", ".join("%s = coalesce(EXCLUDED.%s, gm_monster_spawn_edits.%s)" % (c, c, c) for c in cols)))
    return out


def reset_statements(mid, objects):
    return ["DELETE FROM public.gm_monster_spawn_edits WHERE %s AND updated_by LIKE 'hand:%%'" % _where(mid, objects)]


def applies(columns, reset_rows=()):
    hp = columns.get("maximum_health") is not None or any(r.get("maximum_health") is not None for r in reset_rows)
    return "after_restart" if hp else "hot_reload"


def describe(columns):
    words = {"maximum_health": "HP", "physical_attack": "phys. attack", "magic_attack": "magic attack", "physical_defense": "phys. defence",
             "magic_defense": "magic defence", "hit": "hit", "dodge": "dodge", "critical": "crit", "critical_resistance": "crit resistance"}
    return ", ".join("%s %s" % (words[c], "{:,}".format(v)) for c, v in columns.items() if v is not None)


def save(ctx, mid, spawns, body, actor):
    """POST {objects, values, version, reset?, note?} -> written through the staged layer, then the reload hook."""
    from . import _staging as STG
    objects = _objects(body.get("objects"))
    reset = bool(body.get("reset"))
    columns = {} if reset else clean_values(body.get("values"))
    hand_rows = check(ctx, mid, objects, spawns, columns, reset=reset)
    if reset and not hand_rows:
        raise Bad("these monsters have no hand edit: they already follow the curve")
    names = sorted({s["name"] for s in spawns if int(s["object"]) in set(objects)})
    who = "%s%s (%d monster%s)" % (", ".join(names[:3]), " and more" if len(names) > 3 else "", len(objects), "" if len(objects) == 1 else "s")
    stmts = [W._ver_guard(_parts(mid, objects), body.get("version"), "the hand edits of these monsters")]
    stmts += reset_statements(mid, objects) if reset else statements(mid, objects, columns, actor, body.get("note"))
    act = ("reset to curve: %s" if reset else "hand edit: %s: " + describe(columns)) % who
    when = applies(columns, hand_rows)
    r = W._write(ctx, [common.scope("gm_monster_spawn_edits", _where(mid, objects))], act, stmts,
                 ["gm_monster_spawn_edits." + c for c in FIELDS.values()], applies=when, target="monster hand edits")
    ch = r.get("change") or {}
    # the server's "attributes" reload re-reads the whole override snapshot, spawn-edit rows included (MonsterCurveRuntime),
    # so attack / defence / ratings go live now; an HP change still waits for the restart (the spawn packet is built then)
    r["reload"] = STG._monster_reload(ctx.app, {"tables": ["gm_monster_attributes"], "id": ch.get("id") or "hand",
                                                 "change_id": ch.get("id"), "action": act, "actor": str(actor)})
    r["applies"] = when
    return r


def dump(rows):
    return json.dumps(rows, sort_keys=True, default=str)
