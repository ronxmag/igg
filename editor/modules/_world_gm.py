"""modules/_world_gm.py - GM monsters: placements, spawn HP and stat overrides (World > GM monsters).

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


@W.M.get("gm/maps")
def gm_maps(ctx):
    rows = W._q(ctx, """(SELECT coalesce(json_agg(r ORDER BY r.map_id), '[]') FROM (
        SELECT m.map_id, m.scene_key,
          (SELECT count(*) FROM monster_spawn_definitions d JOIN monster_content_publication p ON p.family = 'monsters' AND
              p.revision = d.revision WHERE d.map_id = m.map_id) AS monsters,
          (SELECT count(*) FROM npc_spawn_definitions d JOIN npc_content_publication p ON p.family = 'npcs' AND
              p.revision = d.revision WHERE d.map_id = m.map_id) AS npcs,
          (SELECT count(*) FROM gm_monster_spawns g WHERE g.map_id = m.map_id) AS gm_monsters,
          (SELECT count(*) FROM gm_monster_spawn_edits g WHERE g.map_id = m.map_id) AS gm_edits,
          (SELECT count(*) FROM gm_monster_attributes g WHERE g.map_id = m.map_id) AS gm_attributes,
          (SELECT count(*) FROM gm_npc_spawns g WHERE g.map_id = m.map_id) AS gm_npcs
        FROM map_templates m) r)""")
    for r in rows:
        r["name"] = W._map_name(ctx, r["map_id"])
    return rows


def _unpack(hexs):
    b = bytes.fromhex(hexs)
    if len(b) < 44:
        return {}
    return {"level": struct.unpack_from("<I", b, W.P_LEVEL)[0], "current_health": struct.unpack_from("<I", b, W.P_CUR_HP)[0],
            "maximum_health": struct.unpack_from("<I", b, W.P_MAX_HP)[0], "facing": round(struct.unpack_from("<f", b, W.P_FACING)[0], 3)}


def _gm_monster_parts(mid):
    return [("gm_monster_spawns", "map_id = %d" % mid, "id"), ("gm_monster_spawn_edits", "map_id = %d" % mid, "object_id"),
            ("gm_monster_attributes", "map_id = %d" % mid, "template_key")]


def _gm_publication_parts():
    return [("monster_content_publication", "family = 'monsters'", "revision")]


@W.M.get(r"gm/map/(\d+)")
def gm_map(ctx, mid):
    """one map: every published monster spawn (position, level, HP from its appearance packet), the published NPCs, and
    the GM rows of that map (placements, per-spawn edits, per-template attribute overrides)."""
    mid = W._int(mid, 0, 255, "map")
    d = W._q(ctx, """json_build_object(
        'published', (SELECT coalesce(json_agg(json_build_object('object_id', d.object_id, 'template_key', d.template_key,
             'name', d.display_name, 'x', round(d.pos_x::numeric, 1), 'z', round(d.pos_z::numeric, 1),
             'head', encode(substring(d.clear_bytes from 1 for 44), 'hex')) ORDER BY d.object_id), '[]')
             FROM monster_spawn_definitions d JOIN monster_content_publication p ON p.family = 'monsters' AND p.revision = d.revision
             WHERE d.map_id = %(m)d),
        'npcs', (SELECT coalesce(json_agg(json_build_object('object_id', d.object_id, 'npc_key', d.npc_key, 'template_key',
             d.template_key, 'x', round(d.pos_x::numeric, 1), 'z', round(d.pos_z::numeric, 1), 'appearance_type', d.appearance_type)
             ORDER BY d.object_id), '[]') FROM npc_spawn_definitions d JOIN npc_content_publication p ON p.family = 'npcs' AND
             p.revision = d.revision WHERE d.map_id = %(m)d),
        'gm_spawns', (SELECT coalesce(json_agg((to_jsonb(g) - 'clear_bytes') || jsonb_build_object('head',
             encode(substring(g.clear_bytes from 1 for 44), 'hex')) ORDER BY g.id), '[]') FROM gm_monster_spawns g WHERE g.map_id = %(m)d),
        'edits', (SELECT coalesce(json_agg(to_jsonb(e) ORDER BY e.object_id), '[]') FROM gm_monster_spawn_edits e WHERE e.map_id = %(m)d),
        'attributes', (SELECT coalesce(json_agg(to_jsonb(a) ORDER BY a.template_key), '[]') FROM gm_monster_attributes a WHERE a.map_id = %(m)d),
        'gm_npcs', (SELECT coalesce(json_agg(to_jsonb(n) ORDER BY n.id), '[]') FROM gm_npc_spawns n WHERE n.map_id = %(m)d))"""
           % {"m": mid})
    for r in d["published"] + d["gm_spawns"]:
        r.update(_unpack(r.pop("head", "") or ""))
    d["map"] = {"id": mid, "name": W._map_name(ctx, mid), "regions": (W._maps(ctx).get(str(mid)) or {}).get("regions") or []}
    d["version"] = W._version(ctx, _gm_monster_parts(mid))
    d["publication_version"] = W._version(ctx, _gm_publication_parts())
    d["object_range"] = [W.GM_OBJECT_FIRST, W.GM_OBJECT_LAST]
    return d


def _stats(v, allow_level=True):
    out = {}
    for c in W.STAT_COLS:
        if c == "level" and not allow_level:
            continue
        x = (v or {}).get(c)
        lo = 1 if c in ("level", "maximum_health") else 0
        out[c] = W._int(x, lo, 10000 if c == "level" else W.INT_MAX, c.replace("_", " "), null=True)
    if out.get("current_health") is not None and out.get("maximum_health") is not None and out["current_health"] > out["maximum_health"]:
        raise Bad("HP at spawn cannot be above max HP")
    return out


@W.M.post("gm/attributes")
def gm_attributes(ctx):
    """POST {map_id, template_key, version, values: {level, ..., critical_resistance} (null = keep the formula), display_name,
    note, delete: bool} - one monster type's combat stats on one map (every spawn of it)."""
    b = ctx.body
    mid = W._int(b.get("map_id"), 0, 255, "map")
    key = W._text(b.get("template_key"), "monster template", 128, rx=r"^[A-Za-z0-9_\-]+$")
    if not W._v(ctx, "(SELECT EXISTS (SELECT 1 FROM monster_spawn_definitions d JOIN monster_content_publication p ON p.family = "
                   "'monsters' AND p.revision = d.revision WHERE d.map_id = %d AND d.template_key = %s) OR EXISTS (SELECT 1 FROM "
                   "gm_monster_spawns WHERE map_id = %d AND template_key = %s))" % (mid, lit(key), mid, lit(key))):
        raise Bad("%s does not spawn on %s: an override there would change nothing" % (key, W._map_name(ctx, mid)))
    parts = _gm_monster_parts(mid)
    where = {"map_id": mid, "template_key": key}
    name = ctx.catalog.name("monster", key) or key
    if b.get("delete"):
        stmts = [W._ver_guard(parts, b.get("version"), "the GM monsters of this map"), common.delete_sql("gm_monster_attributes", where)]
        act = "remove the stat override of %s on %s" % (name, W._map_name(ctx, mid))
    else:
        values = b.get("values") or {}
        if any(values.get(k) not in (None, "") for k in ("current_health", "maximum_health")):
            raise Bad("template HP is ignored by the server; use Set spawn HP to change actual spawn health")
        st = _stats(values)
        if all(v is None for v in st.values()):
            raise Bad("set at least one value (empty = keep the game's own value), or remove the override")
        row = dict(where, display_name=W._text(b.get("display_name", ""), "display name", 255, empty=True),
                   note=W._text(b.get("note", ""), "note", 2000, empty=True), updated_by="gwadmin-web", **st)
        stmts = [W._ver_guard(parts, b.get("version"), "the GM monsters of this map"),
                 W._upsert("gm_monster_attributes", ["map_id", "template_key"], row)]
        act = "stats of %s on %s: %s" % (name, W._map_name(ctx, mid), ", ".join("%s %s" % (k, v) for k, v in st.items() if v is not None))
    r = W._write(ctx, [common.scope("gm_monster_attributes", "map_id = %d AND template_key = %s" % (mid, lit(key)))], act, stmts,
                 ["gm_monster_attributes.*"], guard=["gm_monsters"], target="gm monsters map %d" % mid)
    return _reload_attributes(ctx, r, act)


def _reload_attributes(ctx, r, act):
    """Since W27 the game server reloads monster stats while running: ask it now (its 10 s poll does it anyway)."""
    from . import _staging as STG
    ch = r.get("change") or {}
    r["reload"] = STG._monster_reload(ctx.app, {"tables": ["gm_monster_attributes"], "id": ch.get("id") or "gm-attributes",
                                                 "change_id": ch.get("id"), "action": act,
                                                 "actor": getattr(common.ACTOR, "name", None) or "editor"})
    return r


@W.M.post("gm/spawn-hp")
def gm_spawn_hp(ctx):
    """Set initial/max HP on all existing published and GM spawns of one type/map.

    Like the curve editor: per-object edits for published spawns, packet offsets
    20/24 for GM spawns. Keep placement, enabled state, notes and combat overrides.
    """
    b = ctx.body
    mid = W._int(b.get("map_id"), 0, 255, "map")
    key = W._text(b.get("template_key"), "monster template", 128, rx=r"^[A-Za-z0-9_\-]+$")
    hp = W._int(b.get("maximum_health"), 1, W.INT_MAX, "spawn max HP")
    published = ("SELECT d.map_id, d.object_id FROM monster_spawn_definitions d JOIN monster_content_publication p "
                 "ON p.family = 'monsters' AND p.revision = d.revision WHERE d.map_id = %d AND d.template_key = %s"
                 % (mid, lit(key)))
    gm_where = "map_id = %d AND template_key = %s" % (mid, lit(key))
    count = W._v(ctx, "(SELECT count(*) FROM (%s) s) + (SELECT count(*) FROM gm_monster_spawns WHERE %s)" % (published, gm_where))
    if not count:
        raise Bad("this monster has no existing spawns on this map")
    le = lit(struct.pack("<I", hp).hex())
    stmts = [
        "LOCK TABLE gm_monster_spawns, gm_monster_spawn_edits IN SHARE ROW EXCLUSIVE MODE",
        "LOCK TABLE monster_content_publication, monster_spawn_definitions IN SHARE MODE",
        W._ver_guard(_gm_monster_parts(mid), b.get("version"), "the GM monsters of this map"),
        W._ver_guard(_gm_publication_parts(), b.get("publication_version"), "the published monsters"),
        "INSERT INTO gm_monster_spawn_edits (map_id, object_id, current_health, maximum_health, updated_by) "
        "SELECT s.map_id, s.object_id, %(hp)d, %(hp)d, 'gwadmin-web' FROM (%(pub)s) s "
        "ON CONFLICT (map_id, object_id) DO UPDATE SET current_health = EXCLUDED.current_health, "
        "maximum_health = EXCLUDED.maximum_health, updated_at = now(), updated_by = EXCLUDED.updated_by"
        % {"hp": hp, "pub": published},
        "UPDATE gm_monster_spawns SET clear_bytes = overlay(overlay(clear_bytes placing decode(%s, 'hex') from 21 for 4) "
        "placing decode(%s, 'hex') from 25 for 4), updated_at = now(), updated_by = 'gwadmin-web' WHERE %s"
        % (le, le, gm_where),
    ]
    edit_where = "map_id = %d AND (map_id, object_id) IN (%s)" % (mid, published)
    name = ctx.catalog.name("monster", key) or key
    result = W._write(ctx, [common.scope("gm_monster_spawns", gm_where), common.scope("gm_monster_spawn_edits", edit_where)],
                    "spawn initial/max HP of %s on %s: %s (%s existing spawns)" % (name, W._map_name(ctx, mid), hp, count),
                    stmts, ["gm_monster_spawns.*", "gm_monster_spawn_edits.*"], guard=["gm_monsters"],
                    applies="after_restart", target="gm monsters map %d" % mid)
    result.update(spawns=count, maximum_health=hp)
    return result


@W.M.post("gm/edit")
def gm_edit(ctx):
    """POST {map_id, object_id, version, enabled, pos_x|null, pos_z|null, facing|null, values: {...}, note, delete} - one
    published spawn point: switch it off, move it, or change its stats."""
    b = ctx.body
    mid = W._int(b.get("map_id"), 0, 255, "map")
    oid = W._int(b.get("object_id"), 1, 4294967295, "object id")
    pub = W._q(ctx, "(SELECT to_jsonb(x) FROM (SELECT d.template_key, d.display_name FROM monster_spawn_definitions d JOIN "
                  "monster_content_publication p ON p.family = 'monsters' AND p.revision = d.revision WHERE d.map_id = %d AND "
                  "d.object_id = %d) x)" % (mid, oid))
    if not pub:
        raise Bad("object %d is not a published monster spawn on %s" % (oid, W._map_name(ctx, mid)))
    parts = _gm_monster_parts(mid)
    where = {"map_id": mid, "object_id": oid}
    if b.get("delete"):
        stmts = [W._ver_guard(parts, b.get("version"), "the GM monsters of this map"), common.delete_sql("gm_monster_spawn_edits", where)]
        act = "remove the edit of spawn %d (%s) on %s" % (oid, pub["display_name"], W._map_name(ctx, mid))
    else:
        x = None if b.get("pos_x") in (None, "") else W._float(b.get("pos_x"), "X")
        z = None if b.get("pos_z") in (None, "") else W._float(b.get("pos_z"), "Z")
        if (x is None) != (z is None):
            raise Bad("give both X and Z to move a spawn, or neither")
        fc = None if b.get("facing") in (None, "") else W._float(b.get("facing"), "facing", -1000, 1000)
        st = _stats(b.get("values"))
        en = W._bool(b.get("enabled", True))
        row = dict(where, enabled=en, pos_x=x, pos_z=z, facing=fc, note=W._text(b.get("note", ""), "note", 2000, empty=True),
                   updated_by="gwadmin-web", **st)
        stmts = [W._ver_guard(parts, b.get("version"), "the GM monsters of this map"),
                 W._upsert("gm_monster_spawn_edits", ["map_id", "object_id"], row)]
        act = "spawn %d (%s) on %s: %s" % (oid, pub["display_name"], W._map_name(ctx, mid), "; ".join(
            filter(None, ["off" if not en else "", ("moved to %.1f, %.1f" % (x, z)) if x is not None else "",
                          ", ".join("%s %s" % (k, v) for k, v in st.items() if v is not None)])) or "no change")
    return W._write(ctx, [common.scope("gm_monster_spawn_edits", "map_id = %d AND object_id = %d" % (mid, oid))], act, stmts,
                  ["gm_monster_spawn_edits.*"], guard=["gm_monsters"], target="gm monsters map %d" % mid)


def _free_objects(ctx, mid, n):
    ids = W._q(ctx, """(SELECT coalesce(json_agg(c ORDER BY c), '[]') FROM (SELECT c FROM generate_series(%d, %d) c WHERE c NOT IN (
        SELECT d.object_id FROM monster_spawn_definitions d WHERE d.map_id = %d UNION SELECT d.object_id FROM npc_spawn_definitions d
        WHERE d.map_id = %d UNION SELECT g.object_id FROM gm_monster_spawns g WHERE g.map_id = %d UNION SELECT g.object_id FROM
        gm_npc_spawns g WHERE g.map_id = %d) ORDER BY c LIMIT %d) x)""" % (W.GM_OBJECT_FIRST, W.GM_OBJECT_LAST, mid, mid, mid, mid, n))
    if len(ids) < n:
        raise Bad("only %d free GM object ids (%d-%d) left on this map" % (len(ids), W.GM_OBJECT_FIRST, W.GM_OBJECT_LAST))
    return ids


def _packet(base_hex, oid, x, z, facing, level=None, max_hp=None):
    p = bytearray(bytes.fromhex(base_hex))
    if not 108 <= len(p) <= 1200:
        raise Bad("the template's appearance packet has %d bytes (108-1200 expected)" % len(p))
    mh = max_hp if max_hp is not None else struct.unpack_from("<I", p, W.P_MAX_HP)[0]
    lv = level if level is not None else struct.unpack_from("<I", p, W.P_LEVEL)[0]
    if not mh or not lv:
        raise Bad("level and max HP must be above 0")
    struct.pack_into("<I", p, W.P_OBJECT, oid)
    struct.pack_into("<I", p, W.P_LEVEL, lv)
    struct.pack_into("<I", p, W.P_MAX_HP, mh)
    struct.pack_into("<I", p, W.P_CUR_HP, mh)
    struct.pack_into("<f", p, W.P_X, x)
    struct.pack_into("<f", p, W.P_Z, z)
    struct.pack_into("<f", p, W.P_FACING, facing or 0.0)
    return "\\x" + bytes(p).hex()


@W.M.post("gm/spawn/create")
def gm_spawn_create(ctx):
    """POST {map_id, template_key, version, x, z, facing, count 1-50, spread, name, display_name, level, maximum_health,
    values: {physical_attack ...}} - new spawn points: the appearance packet is copied from a published spawn of that monster
    on that map (as upstream's GM tool does) with the new object id, position, level and HP."""
    b = ctx.body
    mid = W._int(b.get("map_id"), 0, 255, "map")
    key = W._text(b.get("template_key"), "monster template", 128, rx=r"^[A-Za-z0-9_\-]+$")
    base = W._q(ctx, "(SELECT to_jsonb(x) FROM (SELECT d.scene_key, d.display_name, encode(d.clear_bytes, 'hex') AS hex FROM "
                   "monster_spawn_definitions d JOIN monster_content_publication p ON p.family = 'monsters' AND p.revision = "
                   "d.revision WHERE d.map_id = %d AND d.template_key = %s ORDER BY d.object_id LIMIT 1) x)" % (mid, lit(key)))
    if not base:
        raise Bad("%s has no published spawn on %s, so there is no appearance to copy. Pick a monster that already lives on "
                  "this map (the grid lists them)." % (key, W._map_name(ctx, mid)))
    n = W._int(b.get("count", 1), 1, 50, "how many")
    x0, z0 = W._float(b.get("x"), "X"), W._float(b.get("z"), "Z")
    spread = W._float(b.get("spread", 0), "spread", 0, 200)
    fc = W._float(b.get("facing", 0) or 0, "facing", -1000, 1000)
    lvl = W._int(b.get("level"), 1, 10000, "level", null=True)
    mhp = W._int(b.get("maximum_health"), 1, W.INT_MAX, "max HP", null=True)
    st = _stats(b.get("values"), allow_level=False)
    for c in ("current_health", "maximum_health"):
        st.pop(c, None)
    prefix = W._text(b.get("name") or ("GM-" + key)[:100], "name", 100, rx=r"^[\x20-\x7e]+$")
    disp = W._text(b.get("display_name", ""), "display name", 255, empty=True)
    if W._v(ctx, "(SELECT count(*) FROM gm_monster_spawns)") + n > W.GM_MONSTER_MAX:
        raise Bad("the server takes at most %d GM monster spawns" % W.GM_MONSTER_MAX)
    names = [prefix if n == 1 else "%s-%02d" % (prefix, i + 1) for i in range(n)]
    taken = W._q(ctx, "(SELECT coalesce(json_agg(name), '[]') FROM gm_monster_spawns WHERE name IN (%s))" % ", ".join(lit(x) for x in names))
    if taken:
        raise Bad("the name %s is taken (GM spawn names are unique)" % ", ".join(taken))
    ids = _free_objects(ctx, mid, n)
    stmts = [W._ver_guard(_gm_monster_parts(mid), b.get("version"), "the GM monsters of this map")]
    for i, oid in enumerate(ids):
        a = 2 * math.pi * i / n
        x, z = (x0 + math.cos(a) * spread, z0 + math.sin(a) * spread) if n > 1 and spread > 0 else (x0, z0)
        # one rounded value for the row AND the packet: the server refuses a spawn whose pos_x / pos_z differ from the
        # packet's coordinates by more than a few float steps (CapturedMonsterSpawn.Validate)
        x, z = round(x, 2), round(z, 2)
        row = {"name": names[i], "map_id": mid, "scene_key": base["scene_key"], "template_key": key, "display_name": disp,
               "object_id": oid, "pos_x": round(x, 2), "pos_z": round(z, 2), "enabled": True,
               "note": "gwadmin-web (appearance copied from %s)" % key, "updated_by": "gwadmin-web"}
        stmts.append("INSERT INTO gm_monster_spawns (%s, clear_bytes) VALUES (%s, %s::bytea)" % (
            ", ".join(ident(c) for c in row), ", ".join(lit(v) for v in row.values()), lit(_packet(base["hex"], oid, x, z, fc, lvl, mhp))))
        if any(v is not None for v in st.values()):
            stmts.append(W._upsert("gm_monster_spawn_edits", ["map_id", "object_id"], dict(
                {"map_id": mid, "object_id": oid, "enabled": True, "note": "stats of GM spawn " + names[i],
                 "updated_by": "gwadmin-web"}, **{k: v for k, v in st.items() if v is not None})))
    sc = [common.scope("gm_monster_spawns", "map_id = %d AND object_id IN (%s)" % (mid, ", ".join(str(i) for i in ids))),
          common.scope("gm_monster_spawn_edits", "map_id = %d AND object_id IN (%s)" % (mid, ", ".join(str(i) for i in ids)))]
    r = W._write(ctx, sc, "add %d x %s (%s) on %s at %.0f, %.0f" % (n, base["display_name"], key, W._map_name(ctx, mid), x0, z0),
               stmts, ["gm_monster_spawns.*", "gm_monster_spawn_edits.*"], guard=["gm_monsters"], target="gm monsters map %d" % mid)
    r["object_ids"] = ids
    return r


@W.M.post("gm/spawn/update")
def gm_spawn_update(ctx):
    """POST {id, version, name, display_name, enabled, x, z, facing, level, maximum_health, note}: the packet is patched too."""
    b = ctx.body
    sid = W._int(b.get("id"), 1, 2 ** 62, "GM spawn")
    row = W._q(ctx, "(SELECT to_jsonb(x) FROM (SELECT id, map_id, object_id, name, template_key, encode(clear_bytes, 'hex') AS hex "
                  "FROM gm_monster_spawns WHERE id = %d) x)" % sid)
    if not row:
        raise NotFound("no GM monster spawn #%d" % sid)
    mid = int(row["map_id"])
    x, z = round(W._float(b.get("x"), "X"), 2), round(W._float(b.get("z"), "Z"), 2)
    fc = W._float(b.get("facing", 0) or 0, "facing", -1000, 1000)
    lvl = W._int(b.get("level"), 1, 10000, "level", null=True)
    mhp = W._int(b.get("maximum_health"), 1, W.INT_MAX, "max HP", null=True)
    vals = {"name": W._text(b.get("name"), "name", 120, rx=r"^[\x20-\x7e]+$"),
            "display_name": W._text(b.get("display_name", ""), "display name", 255, empty=True),
            "enabled": W._bool(b.get("enabled", True)), "pos_x": round(x, 2), "pos_z": round(z, 2),
            "note": W._text(b.get("note", ""), "note", 2000, empty=True)}
    sets = ", ".join("%s = %s" % (ident(c), lit(v)) for c, v in vals.items())
    pkt = _packet(row["hex"], int(row["object_id"]), x, z, fc, lvl, mhp)
    stmts = [W._ver_guard(_gm_monster_parts(mid), b.get("version"), "the GM monsters of this map"),
             "UPDATE gm_monster_spawns SET %s, clear_bytes = %s::bytea, updated_at = now(), updated_by = 'gwadmin-web' WHERE id = %d"
             % (sets, lit(pkt), sid)]
    return W._write(ctx, [common.scope("gm_monster_spawns", "id = %d" % sid)], "GM spawn %s: %s at %.1f, %.1f%s" % (
        vals["name"], "on" if vals["enabled"] else "off", x, z, (", level %s" % lvl) if lvl else ""), stmts,
        ["gm_monster_spawns.*"], guard=["gm_monsters"], target="gm monsters map %d" % mid)


@W.M.post("gm/spawn/delete")
def gm_spawn_delete(ctx):
    """POST {id, version}: the spawn and its own stat edit (keyed by map + object id), in one transaction."""
    b = ctx.body
    sid = W._int(b.get("id"), 1, 2 ** 62, "GM spawn")
    row = W._q(ctx, "(SELECT to_jsonb(x) FROM (SELECT id, map_id, object_id, name FROM gm_monster_spawns WHERE id = %d) x)" % sid)
    if not row:
        raise NotFound("no GM monster spawn #%d" % sid)
    mid, oid = int(row["map_id"]), int(row["object_id"])
    stmts = [W._ver_guard(_gm_monster_parts(mid), b.get("version"), "the GM monsters of this map"),
             "DELETE FROM gm_monster_spawn_edits WHERE map_id = %d AND object_id = %d" % (mid, oid),
             "DELETE FROM gm_monster_spawns WHERE id = %d" % sid]
    return W._write(ctx, [common.scope("gm_monster_spawns", "id = %d" % sid),
                        common.scope("gm_monster_spawn_edits", "map_id = %d AND object_id = %d" % (mid, oid))],
                  "delete GM spawn %s (object %d on %s)" % (row["name"], oid, W._map_name(ctx, mid)), stmts,
                  ["gm_monster_spawns.*", "gm_monster_spawn_edits.*"], guard=["gm_monsters"], target="gm monsters map %d" % mid)
