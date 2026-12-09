"""modules/hub.py - the Map hub (editor overhaul B, the admin 8 Dec 2026): one page, no scrolling, the world map in the
middle, a filter rail on the left, a drawer on the right that shows whatever you click (NPC, monster, portal, area),
and a table under the map that lists, filters and sorts what the map shows.

The hub is a REGISTRY so other files can add to it without editing this one:
  * backend parts: modules/_hub_<part>.py, imported below; each adds routes to M (GET /api/m/hub/<part>/...) and may
    add map layers to the map payload with @layer("<name>") (fn(ctx, mid, base) -> JSON-able, or None to skip).
  * front-end parts: static/modules/hub-parts/<part>.js, listed by GET /api/m/hub/parts and loaded by hub.js; each
    calls GWHub.layer({...}), GWHub.drawer({...}) or GWHub.rows({...}) (see the comment at the top of hub.js).
Editing still happens on the existing pages and routes (World > GM monsters, NPCs, ...): the drawer links there and
calls the same routes, so every write keeps its checks, staging, change record and Undo.
"""
import importlib
import os

from . import common, world as W
from . import _monster_sections as S

M = common.module(
    "hub", "Map hub", icon={"sprite": 1}, order=1, group="world", status="ready",
    description="The whole world on one page: maps, monsters, NPCs, portals and safe zones; click anything to see and edit it.")

HERE = os.path.dirname(os.path.abspath(__file__))
LAYERS = {}          # name -> fn(ctx, mid, base)


def layer(name):
    def deco(fn):
        LAYERS[name] = fn
        return fn
    return deco


def _rate(ctx, key, default):
    try:
        v = W._v(ctx, "(SELECT to_jsonb(value) FROM server_rates WHERE rate_key = %s)" % common.lit(key))
        return float(v) if v is not None else default
    except Exception:            # noqa: BLE001 - a DB without server_rates still draws the map
        return default


@M.get("maps")
def maps(ctx):
    """every map with its counts (monsters, NPCs, GM rows, portals) for the map picker."""
    from . import _world_gm as G
    rows = G.gm_maps(ctx)
    links = {int(r["map_id"]): int(r["n"]) for r in W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('map_id', map_id, "
                                                             "'n', n)), '[]') FROM (SELECT map_id, count(*) n FROM map_links "
                                                             "GROUP BY map_id) x)")}
    for r in rows:
        r["portals"] = links.get(int(r["map_id"]), 0)
        r["section"] = S.section_of(int(r["map_id"]))
    return rows


@M.get(r"map/(\d+)")
def map_view(ctx, mid):
    """one map for the hub: world/gm/map/<mid> (spawns, NPCs, GM rows, places) plus monster ranks and names, portals
    (map_links) with where they lead, the NPC safe radius, and every registered layer."""
    from . import _world_gm as G
    mid = W._int(mid, 0, 255, "map")
    d = G.gm_map(ctx, mid)
    keys = sorted({p["template_key"] for p in d["published"]} | {g["template_key"] for g in d["gm_spawns"]})
    info = {}
    if keys:
        for t in W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('key', template_key, 'name', display_name, 'boss', is_boss, "
                           "'elite', is_elite)), '[]') FROM (SELECT DISTINCT ON (template_key) * FROM monster_templates WHERE "
                           "template_key = ANY(%s::text[]) ORDER BY template_key, source_key) t)"
                           % common.lit("{" + ",".join(keys) + "}")):
            info[t["key"]] = t
    cat = ctx.catalog
    d["types"] = [{"key": k, "name": cat.name("monster", k) or (info.get(k) or {}).get("name") or k,
                   "rank": S.rank_of(k, (info.get(k) or {}).get("boss"), (info.get(k) or {}).get("elite"),
                                     (info.get(k) or {}).get("name"))} for k in keys]
    for n in d["npcs"]:
        n["name"] = cat.name("npc", n.get("npc_key")) or n.get("npc_key")
    names = {int(r["map_id"]): W._map_name(ctx, int(r["map_id"]))
             for r in W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('map_id', map_id)), '[]') FROM map_templates)")}
    d["portals"] = [dict(p, target_name=names.get(int(p["target_map_id"])) or str(p["target_map_id"])) for p in W._q(ctx, """(
        SELECT coalesce(json_agg(json_build_object('link_index', link_index, 'target_map_id', target_map_id, 'x', pos_x,
          'z', pos_z, 'activation', activation, 'confidence', confidence) ORDER BY link_index), '[]')
        FROM map_links WHERE map_id = %d)""" % mid)]
    # Safe zones (server Game/FactionPvp.cs, Application/North/NorthRules.cs; B10 catalogue): the rectangles are the
    # client's own safe areas compiled into the server (map_safe_areas mirrors them; editing that table changes nothing),
    # attribute NULL/2 = both factions, otherwise only that camp. pvp.npc_safe_radius is a circle round the GM-placed
    # (north camp) NPCs only. Arrival circles (pvp.arrival_safe_radius) exist on Ni Mini Valley, Troy and the Cursed Zone
    # at points compiled into the server, not drawn here.
    try:
        rects = W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('x1', x1, 'z1', z1, 'x2', x2, 'z2', z2, 'attribute', "
                          "attribute) ORDER BY area_index), '[]') FROM map_safe_areas WHERE map_id = %d)" % mid)
    except Exception:            # noqa: BLE001 - older databases have no map_safe_areas
        rects = []
    d["safe"] = {"npc_radius": _rate(ctx, "pvp.npc_safe_radius", 14.0), "arrival_radius": _rate(ctx, "pvp.arrival_safe_radius", 14.0),
                 "rects": rects,
                 "camp_npcs": [{"x": n.get("pos_x"), "z": n.get("pos_z"), "name": n.get("name")} for n in d["gm_npcs"] if n.get("enabled", True)],
                 "note": "Rectangles: the game's own safe areas (fixed in the client and server; shown, not editable). "
                         "Circles: the camp safe zone round each added camp NPC (radius = the pvp.npc_safe_radius server rate)."}
    d["section"] = S.section_of(mid)
    d["layers"] = {}
    for name, fn in LAYERS.items():
        try:
            v = fn(ctx, mid, d)
        except Exception as e:   # noqa: BLE001 - one broken layer must not stop the map
            v = {"error": "%s: %s" % (type(e).__name__, e)}
        if v is not None:
            d["layers"][name] = v
    return d


@M.get("parts")
def parts(ctx):
    """the front-end part files hub.js loads (static/modules/hub-parts/*.js and *.css; rules start .gw-mod-hub), in name order."""
    folder = os.path.join(os.path.dirname(HERE), "static", "modules", "hub-parts")
    try:
        files = os.listdir(folder)
    except OSError:
        files = []
    names = sorted(f for f in files if f.endswith(".js") and not f.startswith("."))
    css = sorted(f for f in files if f.endswith(".css") and not f.startswith("."))
    return {"parts": ["/static/modules/hub-parts/" + f for f in names], "css": ["/static/modules/hub-parts/" + f for f in css]}


for _fn in sorted(os.listdir(HERE)):            # backend parts: modules/_hub_<part>.py
    if _fn.startswith("_hub_") and _fn.endswith(".py"):
        importlib.import_module("modules." + _fn[:-3])
