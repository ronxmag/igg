"""modules/_world_loot.py - Monster loot tables (World > Monster loot). Loot & drops pages, Phase 2 of the editor overhaul.

Moved out of modules/world.py unchanged (editor overhaul, Phase 1) so separate owners never edit the same file. The
routes stay on the World module (same URLs: /api/m/world/...). Helpers are read through `W.` at call time, so tests
that replace W._q / W._write still reach this code. world.py imports this file at its end and re-exports its names.
"""
import json
import math
import urllib.parse
import re
import struct

from . import common, world as W
from .common import Bad, Refused, NotFound, lit, ident


# =========================================================================== monster loot
def _loot_parts_sql(k):
    return [("monster_loot_tables", "template_key = %s" % k, "template_key"),
            ("monster_loot_rules", "template_key = %s" % k, "loot_index")]


def _loot_parts(key):
    return _loot_parts_sql(lit(key))


@W.M.get("loot")
def loot(ctx):
    d = W._q(ctx, """json_build_object(
        'tables', (SELECT coalesce(json_agg(to_jsonb(lt) || jsonb_build_object('version', %s) ORDER BY lt.template_key), '[]')
             FROM monster_loot_tables lt),
        'rules', (SELECT coalesce(json_agg(to_jsonb(r) ORDER BY r.template_key, r.loot_index), '[]') FROM monster_loot_rules r),
        'names', (SELECT coalesce(json_object_agg(template_key, display_name), '{}') FROM (SELECT DISTINCT ON (template_key)
             template_key, display_name FROM monster_templates WHERE template_key IN (SELECT template_key FROM monster_loot_tables)
             ORDER BY template_key, source_key) x))""" % W._ver_expr(_loot_parts_sql("lt.template_key")))
    d["monsters"] = W._q(ctx, """(WITH locations AS (
        SELECT template_key,json_agg(map_id ORDER BY map_id) AS map_ids FROM (
            SELECT d.template_key,d.map_id FROM monster_spawn_definitions d JOIN monster_content_publication p
                ON p.family='monsters' AND p.revision=d.revision
            UNION SELECT template_key,source_map_id FROM monster_templates WHERE source_map_id IS NOT NULL
        ) src GROUP BY template_key), names AS (
            SELECT DISTINCT ON (template_key) template_key,display_name FROM monster_templates ORDER BY template_key,source_key)
        SELECT json_agg(json_build_object('template_key',m.template_key,'name',m.display_name,'map_ids',coalesce(l.map_ids,'[]'))
            ORDER BY m.display_name,m.template_key)
        FROM names m LEFT JOIN locations l USING(template_key))""") or []
    # DynamicDungeonContentMapPolicy.cs supplies these authoritative content maps.
    instance_maps={200,204,205,207,208,209}
    map_ids=sorted({mid for m in d["monsters"] for mid in m["map_ids"]})
    d["maps"]=[{"id":mid,"name":W._map_name(ctx,mid),"kind":"instance" if mid in instance_maps else "world"} for mid in map_ids]
    d["limits"] = {"client_max_drops": W.LOOT_CLIENT_MAX, "max_rules": W.LOOT_RULES_MAX}
    d["problems"] = W._problems(ctx, "loot")
    return d


# A loot table key is a monster template key, or "template@map" for an AREA table: the server uses it for that monster
# killed on that map and falls back to the plain table elsewhere (MonsterLootContentSnapshot.ResolveTableKey).
LOOT_KEY_RX = r"^[A-Za-z0-9_\-]+(?:@\d{1,3})?$"


def _loot_key(ctx, raw):
    key = W._text(urllib.parse.unquote(str(raw or "")), "monster template key", 64, rx=LOOT_KEY_RX)
    base, _, area = key.partition("@")
    if area and not 0 <= int(area) <= 255:
        raise Bad("an area loot table needs a map id from 0 to 255")
    return key, base, (int(area) if area else None)


@W.M.get(r"loot/monster/([A-Za-z0-9_\-]{1,64}(?:(?:@|%40)\d{1,3})?)")
def loot_monster(ctx, raw):
    """one monster (or one area table, template@map): is it a server template, where it spawns (on that map only for an
    area table), its loot table (or version 'new')."""
    key, base, area = _loot_key(ctx, raw)
    info = W._q(ctx, """json_build_object('known', EXISTS (SELECT 1 FROM monster_templates WHERE template_key = %(b)s),
        'name', (SELECT display_name FROM monster_templates WHERE template_key = %(b)s ORDER BY source_key LIMIT 1),
        'rank', (SELECT rank FROM monster_templates WHERE template_key = %(b)s ORDER BY source_key LIMIT 1),
        'spawns', (SELECT coalesce(json_agg(json_build_object('map', map_id, 'count', n) ORDER BY map_id), '[]') FROM (SELECT
             d.map_id, count(*) n FROM monster_spawn_definitions d JOIN monster_content_publication p ON p.family = 'monsters'
             AND p.revision = d.revision WHERE d.template_key = %(b)s %(m)s GROUP BY d.map_id) s),
        'exists', EXISTS (SELECT 1 FROM monster_loot_tables WHERE template_key = %(k)s))""" % {
        "k": lit(key), "b": lit(base), "m": "AND d.map_id = %d" % area if area is not None else ""})
    info["version"] = W._version(ctx, _loot_parts(key)) if info["exists"] else "new"
    info["template_key"], info["base_template"], info["area_map"] = key, base, area
    return info


@W.M.post("loot/save")
def loot_save(ctx):
    """POST {template_key, version, table: {maximum_drops, enabled}, rules: [{loot_index?, item_id, chance_basis_points,
    minimum_quantity, maximum_quantity, enabled, bound_on_pickup, item_quality, item_grade, attributes: [{id, level}]}]}
    - the whole drop list of one monster in one transaction (rules not sent are deleted)."""
    b = ctx.body
    key, base, _ = _loot_key(ctx, b.get("template_key"))
    if not W._monster_known(ctx, base):
        raise Bad("%s is not a monster template of this server (monster_templates)" % base)
    t = b.get("table") or {}
    md = W._int(t.get("maximum_drops"), 1, W.LOOT_CLIENT_MAX, "maximum drops per kill (the client's loot window shows at most %d)"
              % W.LOOT_CLIENT_MAX)
    en = W._bool(t.get("enabled", True))
    rules = list(b.get("rules") or [])
    if len(rules) > W.LOOT_RULES_MAX:
        raise Bad("a monster has at most %d drop rules" % W.LOOT_RULES_MAX)
    used = {int(r["loot_index"]) for r in rules if r.get("loot_index") not in (None, "")}
    free = [i for i in range(W.LOOT_RULES_MAX) if i not in used]
    rows, seen = [], set()
    for i, r in enumerate(rules):
        what = "drop %d" % (i + 1)
        li = W._int(r.get("loot_index"), 0, W.LOOT_RULES_MAX - 1, what + " index", null=True)
        if li is None:
            li = free.pop(0)
        if li in seen:
            raise Bad("two drops use index %d" % li)
        seen.add(li)
        pid, meta = W._item(ctx, r.get("item_id"), what + " item")
        mn = W._int(r.get("minimum_quantity", 1), 1, 255, what + " minimum quantity")
        mx = W._int(r.get("maximum_quantity", mn), mn, 255, what + " maximum quantity")
        if mx > max(1, int(meta.get("overlap") or 1)):
            raise Bad("%s: %s stacks to %s; the maximum quantity %d would not fit one bag cell" % (
                what, meta["name"], meta.get("overlap") or 1, mx))
        row = {"template_key": key, "loot_index": li, "item_id": pid,
               "chance_basis_points": W._int(r.get("chance_basis_points"), 1, 10000, what + " chance (0.01 % - 100 %)"),
               "minimum_quantity": mn, "maximum_quantity": mx, "enabled": W._bool(r.get("enabled", True)),
               "bound_on_pickup": W._bool(r.get("bound_on_pickup"), null=True)}
        row.update(W._grant(ctx, r, what))
        rows.append(row)
    n_on = sum(1 for r in rows if r["enabled"])
    if en and n_on < md:
        raise Bad("a kill may drop up to %d items, but only %d drop rules are on. The server refuses to start when a "
                  "monster can drop more items than it has rules: lower 'maximum drops' or add drops." % (md, n_on))
    parts = _loot_parts(key)
    stmts = [W._ver_guard(parts, b.get("version"), "the loot table of " + key),
             W._upsert("monster_loot_tables", ["template_key"], {"template_key": key, "maximum_drops": md, "enabled": en})]
    keep = sorted(r["loot_index"] for r in rows)
    stmts.append("DELETE FROM monster_loot_rules WHERE template_key = %s%s" % (
        lit(key), (" AND loot_index NOT IN (%s)" % ", ".join(str(x) for x in keep)) if keep else ""))
    stmts += [W._upsert("monster_loot_rules", ["template_key", "loot_index"], r) for r in rows]
    name = ctx.catalog.name("monster", key) or key
    return W._write(ctx, [common.scope(t_, w_) for t_, w_, _ in parts],
                  "loot of %s (%s): up to %d per kill, %d drops%s" % (name, key, md, len(rows), "" if en else ", table off"),
                  stmts, ["monster_loot_tables.*", "monster_loot_rules.*"], guard=["loot"], target="loot " + key)


@W.M.post("loot/delete")
def loot_delete(ctx):
    key, _, _ = _loot_key(ctx, ctx.body.get("template_key"))
    parts = _loot_parts(key)
    stmts = [W._ver_guard(parts, ctx.body.get("version"), "the loot table of " + key),
             "DELETE FROM monster_loot_tables WHERE template_key = %s" % lit(key)]
    return W._write(ctx, [common.scope(t_, w_) for t_, w_, _ in parts], "delete the loot table of %s (%s)" % (
        ctx.catalog.name("monster", key) or key, key), stmts, ["monster_loot_tables.*", "monster_loot_rules.*"],
        guard=["loot"], target="loot " + key)
