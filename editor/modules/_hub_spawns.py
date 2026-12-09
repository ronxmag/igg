"""modules/_hub_spawns.py - Map hub part "spawns" (editor overhaul B1, 8 Dec 2026): act on a drag-selected group of
monsters and fill an area with new ones, from the hub's drawer (static/modules/hub-parts/spawns.js).

Routes (on the hub module, so /api/m/hub/spawns/...):
  POST spawns/batch          move (offset) and/or set level / max HP / on-off for many spawns: ONE write, one Undo.
                             Game (published) spawns get a gm_monster_spawn_edits row (only the asked columns change; the
                             rest of an existing edit stays); GM spawns get their row and appearance packet patched, like
                             world gm/spawn/update does for one.
  POST spawns/fill/preview   where a fill would put new monsters (nothing written)
  POST spawns/fill/apply     the same points as ONE insert of GM spawns, after the version check, the 20000 GM-spawn cap
                             and the free GM object ids of the map (46000-49999)
Layers: "spawns" (caps, free ids, fill-able types, walk map, safe radius bounds) and "transporters" (NPC teleporters on
this map; needs the game server's management port, skipped quietly without it).
Helpers come from _world_gm (packet patching, stats checks, versions) so the checks match World > GM monsters.
"""
import datetime
import hashlib
import math
import random
import struct

from . import common, hub, npcs as N, world as W
from . import _world_gm as G
from .common import Bad, lit

M = hub.M
FILL_MAX = 500          # new spawns per fill (World > GM monsters adds at most 50 at a time)
BATCH_MAX = 5000        # spawns per move / edit
MAP_LIM = 255.5         # the walk map covers -256..256 on both axes
SAFE_KEYS = ("pvp.npc_safe_radius", "pvp.arrival_safe_radius")


# --------------------------------------------------------------------------- shared reads
def _key(v):
    return W._text(v, "monster template", 128, rx=r"^[A-Za-z0-9_\-]+$")


def _plane_for(ctx, mid):
    try:
        return N._plane(N._scene(ctx, mid))
    except Exception:          # noqa: BLE001 - no walk map: fill/move still work, walls are not checked
        return None


def _pts(gm):
    """every monster on the map from a G.gm_map payload: [{object_id, x, z, gm(bool), id, ...}] at its CURRENT place."""
    ed = {int(e["object_id"]): e for e in gm["edits"]}
    out = []
    for p in gm["published"]:
        e = ed.get(int(p["object_id"])) or {}
        out.append({"object_id": int(p["object_id"]), "template_key": p["template_key"], "gm": False, "edit": e or None,
                    "x": float(e["pos_x"]) if e.get("pos_x") is not None else float(p["x"]),
                    "z": float(e["pos_z"]) if e.get("pos_z") is not None else float(p["z"])})
    for g in gm["gm_spawns"]:
        out.append({"object_id": int(g["object_id"]), "template_key": g["template_key"], "gm": True, "id": int(g["id"]),
                    "x": float(g["pos_x"]), "z": float(g["pos_z"]), "facing": g.get("facing") or 0.0, "row": g})
    return out


# --------------------------------------------------------------------------- fill: point generation (pure)
def _box(b):
    if not isinstance(b, (list, tuple)) or len(b) != 4:
        raise Bad("draw a box on the map first")
    x1, z1, x2, z2 = (W._float(v, "box corner", -MAP_LIM, MAP_LIM) for v in b)
    x1, x2 = sorted((x1, x2))
    z1, z2 = sorted((z1, z2))
    if x2 - x1 < 1 or z2 - z1 < 1:
        raise Bad("the box is too small: drag a bigger area")
    return x1, z1, x2, z2


def fill_points(box, count=None, spacing=None, gap=3.0, plane=None, avoid=(), seed=0, limit=FILL_MAX):
    """Spread points over box = (x1, z1, x2, z2): a jittered grid, shuffled with a fixed seed (the same inputs always give
    the same points, so the preview is what Apply writes). count = how many; spacing = one every N units (as many as fit,
    up to limit). gap = the least distance to another new point and to the monsters already there (avoid). Spots on
    unwalkable ground (plane) are skipped. Returns (points, info)."""
    x1, z1, x2, z2 = box
    w, d = x2 - x1, z2 - z1
    want = min(int(count), limit) if count else limit
    cell = float(spacing) if spacing else math.sqrt(w * d / max(1, want))
    cell = max(cell, gap, 0.5)
    rng = random.Random(seed)
    info = {"walls": 0, "crowded": 0, "wanted": want if count else None}
    taken = [(float(x), float(z)) for x, z in avoid]
    out = []

    def grid(c):
        nx, nz = max(1, int(math.ceil(w / c - 1e-9))), max(1, int(math.ceil(d / c - 1e-9)))
        sx, sz = w / nx, d / nz
        pts = [(x1 + (i + 0.5 + rng.uniform(-0.3, 0.3)) * sx, z1 + (j + 0.5 + rng.uniform(-0.3, 0.3)) * sz)
               for i in range(nx) for j in range(nz)]
        rng.shuffle(pts)
        return pts

    passes = [cell] if spacing else [cell, cell * 0.6, cell * 0.4]     # count mode: denser fallbacks make up for walls
    seen = set()
    for c in passes:
        if len(out) >= want or c < gap * 0.99 and c != cell:
            break
        for x, z in grid(c):
            if len(out) >= want:
                break
            x, z = round(x, 2), round(z, 2)
            if (x, z) in seen:
                continue
            seen.add((x, z))
            if plane is not None and not N.clear_of_walls(plane, x, z, 1.0):
                info["walls"] += 1
                continue
            if any((x - a) ** 2 + (z - b) ** 2 < gap * gap for a, b in taken):
                info["crowded"] += 1
                continue
            taken.append((x, z))
            out.append((x, z))
    out.sort(key=lambda p: (p[1], p[0]))
    info["placed"] = len(out)
    return out, info


def _fill_args(ctx, b):
    mid = W._int(b.get("map_id"), 0, 255, "map")
    key = _key(b.get("template_key"))
    box = _box(b.get("box"))
    mode = b.get("mode") or ("spacing" if b.get("spacing") not in (None, "") and not b.get("count") else "count")
    count = W._int(b.get("count"), 1, FILL_MAX, "how many") if mode == "count" else None
    spacing = W._float(b.get("spacing"), "spacing", 1, 200) if mode == "spacing" else None
    gap = W._float(b.get("gap", 3) if b.get("gap") not in (None, "") else 3, "least distance", 0, 100)
    avoid_walls = W._bool(b.get("avoid_walls", True))
    keep_clear = W._bool(b.get("keep_clear", True))
    shuffle = W._int(b.get("shuffle", 0) or 0, 0, 1_000_000, "shuffle")
    lvl = W._int(b.get("level"), 1, 10000, "level", null=True)
    mhp = W._int(b.get("maximum_health"), 1, W.INT_MAX, "max HP", null=True)
    return dict(mid=mid, key=key, box=box, mode=mode, count=count, spacing=spacing, gap=gap, avoid_walls=avoid_walls,
                keep_clear=keep_clear, shuffle=shuffle, level=lvl, maximum_health=mhp)


def _seed(a):
    s = "%(mid)d|%(key)s|%(box)s|%(mode)s|%(count)s|%(spacing)s|%(gap)s|%(shuffle)s" % dict(a, box=",".join("%.2f" % v for v in a["box"]))
    return int(hashlib.md5(s.encode()).hexdigest()[:12], 16)


def _base(ctx, mid, key):
    base = W._q(ctx, "(SELECT to_jsonb(x) FROM (SELECT d.scene_key, d.display_name, encode(d.clear_bytes, 'hex') AS hex FROM "
                     "monster_spawn_definitions d JOIN monster_content_publication p ON p.family = 'monsters' AND p.revision = "
                     "d.revision WHERE d.map_id = %d AND d.template_key = %s ORDER BY d.object_id LIMIT 1) x)" % (mid, lit(key)))
    if not base:
        raise Bad("%s has no game spawn on %s, so there is no look to copy. Pick a monster that already lives on this map."
                  % (key, W._map_name(ctx, mid)))
    return base


def _room(ctx, mid):
    total = int(W._v(ctx, "(SELECT count(*) FROM gm_monster_spawns)") or 0)
    used = int(W._v(ctx, """(SELECT count(*) FROM (SELECT object_id FROM monster_spawn_definitions WHERE map_id = %(m)d
        UNION SELECT object_id FROM npc_spawn_definitions WHERE map_id = %(m)d UNION SELECT object_id FROM gm_monster_spawns
        WHERE map_id = %(m)d UNION SELECT object_id FROM gm_npc_spawns WHERE map_id = %(m)d) u WHERE object_id BETWEEN %(a)d
        AND %(b)d)""" % {"m": mid, "a": W.GM_OBJECT_FIRST, "b": W.GM_OBJECT_LAST}) or 0)
    free = W.GM_OBJECT_LAST - W.GM_OBJECT_FIRST + 1 - used
    return {"gm_total": total, "gm_max": W.GM_MONSTER_MAX, "gm_left": max(0, W.GM_MONSTER_MAX - total), "free_ids": free,
            "fill_max": FILL_MAX}


def _too_many(ctx, mid, n, room):
    if n > room["gm_left"]:
        return ("The server holds at most %s added monsters in all and %s are used, so only %s more fit (you asked for %d)."
                % ("{:,}".format(W.GM_MONSTER_MAX), "{:,}".format(room["gm_total"]), "{:,}".format(room["gm_left"]), n))
    if n > room["free_ids"]:
        return ("%s has room for %d more added monsters (each needs one of the map's %d spare numbers); you asked for %d."
                % (W._map_name(ctx, mid), room["free_ids"], W.GM_OBJECT_LAST - W.GM_OBJECT_FIRST + 1, n))
    return None


def _plan_fill(ctx, b):
    a = _fill_args(ctx, b)
    gm = G.gm_map(ctx, a["mid"])
    plane = _plane_for(ctx, a["mid"]) if a["avoid_walls"] else None
    avoid = [(p["x"], p["z"]) for p in _pts(gm)] if a["keep_clear"] else []
    pts, info = fill_points(a["box"], a["count"], a["spacing"], a["gap"], plane, avoid, _seed(a))
    info.update(walk_map=plane is not None or not a["avoid_walls"], version=gm["version"])
    if a["avoid_walls"] and plane is None:
        info["note"] = "This map has no walk map in the editor, so walls are not checked: look at the preview."
    return a, gm, pts, info


@M.post("spawns/fill/preview")
def fill_preview(ctx):
    """POST {map_id, template_key, box: [x1, z1, x2, z2], mode: count|spacing, count, spacing, gap, avoid_walls, keep_clear,
    shuffle, level, maximum_health} -> {points: [[x, z]], placed, walls, crowded, room, refused, version}. Writes nothing."""
    a, gm, pts, info = _plan_fill(ctx, ctx.body)
    _base(ctx, a["mid"], a["key"])
    room = _room(ctx, a["mid"])
    info.update(points=[[x, z] for x, z in pts], room=room, refused=_too_many(ctx, a["mid"], len(pts), room),
                template_key=a["key"], name=ctx.catalog.name("monster", a["key"]) or a["key"])
    return info


@M.post("spawns/fill/apply")
def fill_apply(ctx):
    """POST the preview's body + version (the map's GM version the preview showed) -> the same points as new GM spawns, in
    ONE write (one Undo). Refused when the map changed, or when the cap or the map's free object ids are exceeded."""
    b = ctx.body
    a, gm, pts, info = _plan_fill(ctx, b)
    if not pts:
        raise Bad("nothing to add: no free walkable spot in the box (try a bigger box, a smaller least distance, or turn off "
                  "'keep clear of monsters already there')")
    want = b.get("expect")
    if want is not None and int(want) != len(pts):
        raise Bad("the map changed since the preview (%s points then, %d now): preview again" % (want, len(pts)))
    mid, key = a["mid"], a["key"]
    base = _base(ctx, mid, key)
    room = _room(ctx, mid)
    msg = _too_many(ctx, mid, len(pts), room)
    if msg:
        raise Bad(msg + " Nothing was added.")
    ids = G._free_objects(ctx, mid, len(pts))
    stamp = datetime.datetime.now().strftime("%y%m%d%H%M%S")
    names = ["F%s-%s-%03d" % (stamp, key[:96], i + 1) for i in range(len(pts))]
    if W._v(ctx, "(SELECT count(*) FROM gm_monster_spawns WHERE name LIKE %s)" % lit("F%s-%%" % stamp)):
        raise Bad("another fill was saved this second: try again")
    rng = random.Random(_seed(a) ^ 0x5A5A)
    rows = []
    for (x, z), oid, nm in zip(pts, ids, names):
        fc = round(rng.uniform(-math.pi, math.pi), 3)
        row = {"name": nm, "map_id": mid, "scene_key": base["scene_key"], "template_key": key, "display_name": "",
               "object_id": oid, "pos_x": x, "pos_z": z, "enabled": True,
               "note": "gwadmin-web hub fill (look copied from %s)" % key, "updated_by": "gwadmin-web"}
        rows.append("(%s, %s::bytea)" % (", ".join(lit(v) for v in row.values()),
                                         lit(G._packet(base["hex"], oid, x, z, fc, a["level"], a["maximum_health"]))))
    cols = ["name", "map_id", "scene_key", "template_key", "display_name", "object_id", "pos_x", "pos_z", "enabled", "note",
            "updated_by"]
    stmts = ["LOCK TABLE gm_monster_spawns IN SHARE ROW EXCLUSIVE MODE",
             W._ver_guard(G._gm_monster_parts(mid), b.get("version"), "the GM monsters of this map"),
             # the cap again inside the transaction (another map may have been filled meanwhile)
             "DO $gwf$ BEGIN IF (SELECT count(*) FROM gm_monster_spawns) + %d > %d THEN RAISE EXCEPTION 'gwadmin: the "
             "server holds at most %d added monsters; nothing was added'; END IF; END $gwf$" % (len(pts), W.GM_MONSTER_MAX,
                                                                                               W.GM_MONSTER_MAX),
             "INSERT INTO gm_monster_spawns (%s, clear_bytes) VALUES %s" % (", ".join(cols), ", ".join(rows))]
    where = "map_id = %d AND object_id IN (%s)" % (mid, ", ".join(str(i) for i in ids))
    name = ctx.catalog.name("monster", key) or base["display_name"] or key
    x1, z1, x2, z2 = a["box"]
    r = W._write(ctx, [common.scope("gm_monster_spawns", where), common.scope("gm_monster_spawn_edits", where)],
                 "fill %d x %s on %s (area X %.0f..%.0f, Z %.0f..%.0f)" % (len(pts), name, W._map_name(ctx, mid), x1, x2, z1, z2),
                 stmts, ["gm_monster_spawns.*", "gm_monster_spawn_edits.*"], guard=["gm_monsters"],
                 target="gm monsters map %d" % mid)
    r.update(object_ids=ids, added=len(pts), walls=info["walls"], crowded=info["crowded"])
    return r


# --------------------------------------------------------------------------- batch: move / edit many
def _batch_args(b):
    mv = b.get("move") or {}
    dx = W._float(mv.get("dx", 0) or 0, "move X", -512, 512)
    dz = W._float(mv.get("dz", 0) or 0, "move Z", -512, 512)
    st = b.get("set") or {}
    lvl = W._int(st.get("level"), 1, 10000, "level", null=True)
    mhp = W._int(st.get("maximum_health"), 1, W.INT_MAX, "max HP", null=True)
    en = None if st.get("enabled") in (None, "") else W._bool(st.get("enabled"))
    return dx, dz, lvl, mhp, en


def plan_batch(sel, dx, dz, lvl, mhp, en, plane=None, allow_walls=False):
    """Pure: what each selected spawn becomes. sel = _pts() entries. Returns (edits, gms, problems):
    edits = rows for gm_monster_spawn_edits (only the changed columns + keys), gms = {id, x, z, enabled, level, max_hp,
    hex, object_id, facing} for gm_monster_spawns."""
    moving = bool(dx or dz)
    edits, gms, off_map, walls = [], [], [], []
    for p in sel:
        x, z = (round(p["x"] + dx, 2), round(p["z"] + dz, 2)) if moving else (p["x"], p["z"])
        if moving:
            if not (-MAP_LIM <= x <= MAP_LIM and -MAP_LIM <= z <= MAP_LIM):
                off_map.append(p["object_id"])
            elif plane is not None and not allow_walls and N._blocked(plane, x, z):
                walls.append(p["object_id"])
        if p["gm"]:
            g = p["row"]
            gms.append({"id": p["id"], "object_id": p["object_id"], "x": round(x, 2), "z": round(z, 2), "hex": g["hex"],
                        "facing": float(p.get("facing") or 0.0), "level": lvl, "max_hp": mhp,
                        "enabled": g.get("enabled", True) if en is None else en})
        else:
            row = {"object_id": p["object_id"]}
            if moving:
                row.update(pos_x=x, pos_z=z)
            if lvl is not None:
                row["level"] = lvl
            if mhp is not None:
                row.update(maximum_health=mhp, current_health=mhp)
            if en is not None:
                row["enabled"] = en
            edits.append(row)
    problems = []
    if off_map:
        problems.append("%d would land off the map (the map runs from -256 to 256)" % len(off_map))
    if walls:
        problems.append("%d would stand on unwalkable ground (tick 'allow walls' to move them anyway)" % len(walls))
    return edits, gms, problems


def _edit_sql(mid, rows):
    """one INSERT ... ON CONFLICT per set of changed columns: an existing edit keeps every column not asked for."""
    by = {}
    for r in rows:
        by.setdefault(tuple(sorted(k for k in r if k != "object_id")), []).append(r)
    out = []
    for cols, rs in by.items():
        if not cols:
            continue
        allc = ["map_id", "object_id"] + list(cols) + ["updated_by"]
        vals = ", ".join("(%s)" % ", ".join([str(mid), str(int(r["object_id"]))] + [lit(r[c]) for c in cols] + [lit("gwadmin-web")])
                         for r in rs)
        sets = ", ".join("%s = EXCLUDED.%s" % (c, c) for c in list(cols) + ["updated_by"])
        out.append("INSERT INTO gm_monster_spawn_edits (%s) VALUES %s ON CONFLICT (map_id, object_id) DO UPDATE SET %s, "
                   "updated_at = now()" % (", ".join(allc), vals, sets))
    return out


@M.post("spawns/batch")
def batch(ctx):
    """POST {map_id, version, object_ids: [...], move: {dx, dz}, set: {level, maximum_health, enabled}, allow_walls}:
    move and/or change many spawns (game and GM-added) in ONE write. Columns not asked for keep their value."""
    b = ctx.body
    mid = W._int(b.get("map_id"), 0, 255, "map")
    want = b.get("object_ids")
    if not isinstance(want, list) or not want:
        raise Bad("select some monsters first")
    if len(want) > BATCH_MAX:
        raise Bad("at most %d monsters at a time (%d selected)" % (BATCH_MAX, len(want)))
    want = {W._int(o, 1, 4294967295, "object id") for o in want}
    dx, dz, lvl, mhp, en = _batch_args(b)
    if not (dx or dz) and lvl is None and mhp is None and en is None:
        raise Bad("nothing to change: give an offset, a level, a max HP or on/off")
    gm = G.gm_map(ctx, mid)
    hexes = {int(g["id"]): g for g in W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('id', id, 'hex', encode(clear_bytes, "
                                                "'hex'), 'enabled', enabled)), '[]') FROM gm_monster_spawns WHERE map_id = %d)" % mid)}
    sel = []
    for p in _pts(gm):
        if p["object_id"] in want:
            if p["gm"]:
                p["row"] = hexes[p["id"]]
            sel.append(p)
    missing = want - {p["object_id"] for p in sel}
    if missing:
        raise Bad("%d of the selected monsters are no longer on %s: reload the map" % (len(missing), W._map_name(ctx, mid)))
    plane = _plane_for(ctx, mid) if (dx or dz) else None
    edits, gms, problems = plan_batch(sel, dx, dz, lvl, mhp, en, plane, W._bool(b.get("allow_walls", False)))
    if problems:
        raise Bad("Nothing was changed: " + "; ".join(problems) + ".")
    stmts = ["LOCK TABLE gm_monster_spawns, gm_monster_spawn_edits IN SHARE ROW EXCLUSIVE MODE",
             W._ver_guard(G._gm_monster_parts(mid), b.get("version"), "the GM monsters of this map")]
    stmts += _edit_sql(mid, edits)
    if gms:
        vals = ", ".join("(%d, %s::real, %s::real, %s::boolean, %s::bytea)" % (
            g["id"], lit(g["x"]), lit(g["z"]), lit(bool(g["enabled"])),
            lit(G._packet(g["hex"], g["object_id"], g["x"], g["z"], g["facing"], g["level"], g["max_hp"]))) for g in gms)
        stmts.append("UPDATE gm_monster_spawns s SET pos_x = v.x, pos_z = v.z, enabled = v.en, clear_bytes = v.pkt, "
                     "updated_at = now(), updated_by = 'gwadmin-web' FROM (VALUES %s) v(id, x, z, en, pkt) WHERE s.id = v.id" % vals)
        if lvl is not None or mhp is not None:
            # a GM spawn's own stat edit (rare) would override the packet: keep it in step
            sets = ", ".join(filter(None, ["level = CASE WHEN level IS NULL THEN NULL ELSE %d END" % lvl if lvl is not None else "",
                                           "maximum_health = CASE WHEN maximum_health IS NULL THEN NULL ELSE %d END, "
                                           "current_health = CASE WHEN current_health IS NULL THEN NULL ELSE %d END" % (mhp, mhp)
                                           if mhp is not None else ""]))
            stmts.append("UPDATE gm_monster_spawn_edits SET %s, updated_at = now() WHERE map_id = %d AND object_id IN (%s)"
                         % (sets, mid, ", ".join(str(g["object_id"]) for g in gms)))
    oids = ", ".join(str(o) for o in sorted(want))
    sc = [common.scope("gm_monster_spawn_edits", "map_id = %d AND object_id IN (%s)" % (mid, oids))]
    if gms:
        sc.append(common.scope("gm_monster_spawns", "id IN (%s)" % ", ".join(str(g["id"]) for g in gms)))
    what = ", ".join(filter(None, [("moved %+.1f, %+.1f" % (dx, dz)) if (dx or dz) else "",
                                   ("level %d" % lvl) if lvl is not None else "", ("max HP %d" % mhp) if mhp is not None else "",
                                   ("on" if en else "off") if en is not None else ""]))
    r = W._write(ctx, sc, "%d monsters on %s: %s" % (len(sel), W._map_name(ctx, mid), what), stmts,
                 ["gm_monster_spawns.*", "gm_monster_spawn_edits.*"], guard=["gm_monsters"], target="gm monsters map %d" % mid)
    r.update(changed=len(sel), game=len(edits), gm=len(gms))
    return r


# --------------------------------------------------------------------------- layers
@hub.layer("spawns")
def _layer_spawns(ctx, mid, d):
    room = _room(ctx, mid)
    fillable = W._q(ctx, "(SELECT coalesce(json_agg(DISTINCT d.template_key), '[]') FROM monster_spawn_definitions d JOIN "
                         "monster_content_publication p ON p.family = 'monsters' AND p.revision = d.revision WHERE d.map_id = %d)" % mid)
    safe = {}
    try:
        for r in W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('key', rate_key, 'value', value, 'min', min_value, "
                           "'max', max_value)), '[]') FROM server_rates WHERE rate_key IN (%s))" % ", ".join(lit(k) for k in SAFE_KEYS)):
            safe[r["key"]] = {"value": float(r["value"]), "min": float(r["min"]), "max": float(r["max"])}
    except Exception:            # noqa: BLE001 - an older database without server_rates: the radius is shown, not editable
        pass
    return dict(room, fillable=sorted(fillable), walk_map=_plane_for(ctx, mid) is not None, safe=safe,
                publication_version=d.get("publication_version"))


@hub.layer("transporters")
def _layer_transporters(ctx, mid, d):
    """NPCs on this map that teleport players, with their destinations (from the running game server)."""
    if not common.mgmt_port(ctx.app):
        return {"unavailable": "Teleporter destinations come from the running game server, which this editor is not connected to."}
    try:                         # 2 s, not npcs._content's 8 s: a restarting server must not stall every map load
        st, doc = common._http("GET", common.mgmt_port(ctx.app), "/npc-content", timeout=2.0)
    except Exception as e:       # noqa: BLE001 - server down: say so, the map still draws
        return {"unavailable": "The game server did not answer (%s)." % type(e).__name__}
    if st != 200 or not isinstance(doc, dict):
        return {"unavailable": "This game server does not list its teleporters (HTTP %s)." % st}
    here = [n for n in doc.get("npcs") or [] if n.get("map") == mid and n.get("transporter")]
    keys = {n["key"] for n in here}
    names = {}
    for t in doc.get("teleports") or []:
        if t.get("npc") in keys and t.get("target_map") not in names:
            names[t.get("target_map")] = W._map_name(ctx, int(t["target_map"])) if t.get("target_map") is not None else "?"
    return {"npcs": [{"key": n["key"], "name": ctx.catalog.name("npc", n["key"]) or n["key"], "x": n.get("x"), "z": n.get("z"),
                      "teleports": [{"sub": t.get("sub"), "target_map": t.get("target_map"),
                                     "target_name": names.get(t.get("target_map")), "x": t.get("x"), "z": t.get("z"),
                                     "level": t.get("level")} for t in doc.get("teleports") or [] if t.get("npc") == n["key"]]}
                     for n in here]}
