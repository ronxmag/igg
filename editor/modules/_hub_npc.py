"""modules/_hub_npc.py - the Map hub's NPC part (the admin 8 Dec 2026, B1 "click an NPC to see its dialogue, quests, shop and
functions, and edit them there" and B3 "every NPC function"). Front end: static/modules/hub-parts/npc.js.

What an NPC does comes from five places; this file joins them per NPC:
  * code   (data/npc_functions.json, built from the server source by build_npc_functions.py): scripted dialogues,
           capital shops and services, compiled teleporter buttons, one-off NPCs. Which NPC runs what = a code release.
  * database, read at start-up: dialogue routes (npc_dialogue_bindings; sealed), greeting texts (npc_dialogue_texts;
           the NPC greetings page publishes them), quest givers and takers (npc_spawn_references + the server's quest
           roster), quest reward overrides, GM NPCs (gm_npc_spawns).
  * database, read live (15 s): shop lists (npc_shop_overrides), teleporter menus (npc_teleport_menu / _overrides),
           server switches (server_rates).
  * client text: the option lines (npc_menu_text.json; next client update).
  * the running game server (/npc-content on the management port): the compiled shop lists and teleport buttons. Not
    there = "not connected"; everything else still shows.
Each function carries `applies` in the words of the B10 catalogue: Live, Server restart, Client publish, Code release.

Read-only routes only. Every edit in the drawer calls the existing routes (npcs/shop/save, npcs/teleport/menu/save,
world/quest/save, npc_dialogue/preview+publish, rates/save), so checks, change record and Undo stay where they are.
"""
import json
import os
import re
import threading
import time

from . import common, hub, world as W
from . import _npc_menu as MENU

DATA = os.path.join(common.HERE, "data", "npc_functions.json")
SHOPS = os.path.join(common.CATALOG_DIR, "shops.json")
LIVE, RESTART, CLIENT, CODE = "Live", "Server restart", "Client publish", "Code release"
CONTENT_TTL = 15.0
_lock = threading.Lock()
_cache = {}

# The client's function types (dialog index) in words. Keyed by the NpcFun.lua constant without NPC_FLAG_SYS_.
TYPE_WORDS = {
    "TRANMIT": "Teleporter", "CREDIT_EXCHANGE": "Reputation", "WAR": "Battlefield", "BREAK": "Gear mentor (forge)",
    "ALTAR": "Guild altar", "GUILDQUEST": "Guild quests", "REPETITION": "Instance caller", "SIGNACT": "Faction crier",
    "SANLOAD": "Holy suit design", "EMENT": "Holy stone", "PET": "Pet manager", "HPMP": "Duel Arena services",
    "PETT": "Pet point reset", "VOCATION": "Class suit", "FARM": "Lelantine Farm", "STAYREWARD": "Online award",
    "WAREHOUSE": "Warehouse", "ENHANCER": "Origin enhancer", "JUNPAI": "Duel Arena", "MONEY": "B-Gold trader",
}
BEHAVIOUR_WORDS = {1: "Gear mentor", 2: "Origin enhancer", 3: "Holy suit design", 4: "Holy stone", 5: "Class suit",
                   6: "Pet manager", 7: "Pet point reset", 8: "Faction crier", 9: "Online award", 10: "Warehouse",
                   11: "Instance caller", 12: "Reputation exchange", 13: "Capital services", 14: "Teleporter",
                   15: "Battlefield teleporter", 16: "Duel Arena teleporter", 17: "Duel Arena services",
                   18: "Farm return teleporter", 19: "Lelantine Farm"}
TELEPORT_BEHAVIOURS = {14, 15, 16, 18}
# shops.json names the Athens merchant shelves without the "Athens" prefix, and a few kinds differently.
SHOP_CATALOGUE = {"PointExchanger": "PointExchangerShop", "SkillVendor": "SkillVendor", "PropsVendor": "PropsVendor"}


def code():
    """data/npc_functions.json (cached by mtime); {} when it is missing."""
    try:
        st = os.stat(DATA)
    except OSError:
        return {}
    with _lock:
        if _cache.get("code_mtime") != st.st_mtime:
            with open(DATA, encoding="utf-8") as f:
                _cache.update(code=json.load(f), code_mtime=st.st_mtime)
        return _cache["code"]


def shop_catalogue():
    try:
        st = os.stat(SHOPS)
    except OSError:
        return {}
    with _lock:
        if _cache.get("shops_mtime") != st.st_mtime:
            with open(SHOPS, encoding="utf-8") as f:
                _cache.update(shops=(json.load(f).get("server_catalogues") or {}), shops_mtime=st.st_mtime)
        return _cache["shops"]


def catalogue_shelf(kind):
    """The compiled shelf of a shop kind from the client catalogue (display only), or None."""
    shelves = shop_catalogue()
    for name in (SHOP_CATALOGUE.get(kind), kind, re.sub(r"^Athens(?=[A-Z])", "", kind)):
        if name and name in shelves:
            return shelves[name]
    return None


def content(ctx):
    """The running game server's /npc-content (cached 15 s), or None when there is no management port or it fails."""
    port = common.mgmt_port(ctx.app)
    if not port:
        return None
    now = time.monotonic()
    with _lock:
        hit = _cache.get(("content", port))
        if hit and now - hit[0] < CONTENT_TTL:
            return hit[1]
    try:
        st, doc = common._http("GET", port, "/npc-content", timeout=4.0)
    except Exception:            # noqa: BLE001 - not connected is a normal state for this page
        st, doc = 0, None
    doc = doc if st == 200 and isinstance(doc, dict) else None
    with _lock:
        _cache[("content", port)] = (now, doc)
    return doc


def type_words(dialog_index):
    t = ((MENU.menu_data() or {}).get("types") or {}).get(str(dialog_index)) or {}
    const = (t.get("const") or "").replace("NPC_FLAG_SYS_", "").replace("NPC_FLAG_", "")
    return TYPE_WORDS.get(const) or (const.replace("_", " ").capitalize() if const else "Function %s" % dialog_index)


def split_words(name):
    s = re.sub(r"(?<=[a-z])(?=[A-Z])", " ", name or "")
    return s[:1] + s[1:].lower()


# ------------------------------------------------------------------------------------------------- per-map index
def _routes(ctx, keys):
    if not keys:
        return {}
    rows = W._q(ctx, """(SELECT coalesce(json_agg(json_build_object('npc_key', b.npc_key, 'route_order', b.route_order,
      'profile', p.profile_key, 'dialog_index', p.dialog_index, 'behavior', p.behavior,
      'subs', (SELECT coalesce(json_agg(e.sub_id ORDER BY e.menu_order), '[]') FROM npc_dialogue_profile_entries e
               WHERE e.revision = p.revision AND e.profile_key = p.profile_key)) ORDER BY b.npc_key, b.route_order), '[]')
      FROM npc_dialogue_bindings b JOIN npc_dialogue_profiles p ON p.revision = b.revision AND p.profile_key = b.profile_key
      WHERE b.revision = (SELECT revision FROM npc_dialogue_publication WHERE family = 'npc-dialogues')
        AND b.npc_key = ANY(%s::text[]))""" % common.lit("{" + ",".join(keys) + "}")) or []
    out = {}
    for r in rows:
        out.setdefault(r["npc_key"], []).append(r)
    return out


def _quest_refs(ctx, keys):
    """npc_key -> [{quest, role}] from the published quest references and the server's own quest roster."""
    out = {}
    if not keys:
        return out
    for r in W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('q', quest_id, 'role', role, 'npc', npc_key)), '[]') "
                       "FROM npc_spawn_references WHERE npc_key = ANY(%s::text[]))" % common.lit("{" + ",".join(keys) + "}")) or []:
        out.setdefault(r["npc"], {})[(r["q"], r["role"])] = True
    from . import skills as SK
    want = set(keys)
    for q in ((SK.quest_rules() or {}).get("quests") or {}).values():
        for role, k in (("giver", q.get("giver")), ("responder", q.get("responder"))):
            if k in want:
                out.setdefault(k, {})[(q.get("id"), role)] = True
    return {k: [{"quest": q, "role": role} for (q, role) in sorted(v, key=lambda x: (x[0] or 0, x[1]))] for k, v in out.items()}


def _keys_in(ctx, table, keys, col="npc_key"):
    if not keys:
        return set()
    try:
        return set(W._q(ctx, "(SELECT coalesce(json_agg(DISTINCT %s), '[]') FROM %s WHERE %s = ANY(%s::text[]))"
                        % (col, table, col, common.lit("{" + ",".join(keys) + "}"))) or [])
    except Exception:            # noqa: BLE001 - a missing table (older server) = none
        return set()


def _code_functions(key, doc):
    """The code half for one NPC: [{kind, name, applies, ...}]."""
    out = []
    for x in (doc.get("scripted") or {}).get(key, []):
        out.append({"kind": "scripted", "name": x["name"], "fn": x.get("fn"), "menu": x.get("menu") or [],
                    "only_while": x.get("only_while"), "switches": x.get("switches") or [], "applies": CODE})
    kind = (doc.get("services") or {}).get(key)
    if kind:
        shop = kind in (doc.get("shop_kinds") or [])
        out.append({"kind": "shop" if shop else "service", "service": kind,
                    "name": (doc.get("service_names") or {}).get(kind) or split_words(kind),
                    "switches": (doc.get("service_switches") or {}).get(kind, []), "applies": LIVE if shop else CODE})
    if key in (doc.get("transporters") or {}):
        out.append({"kind": "teleport", "name": "Teleporter", "buttons": [dict(b) for b in doc["transporters"][key]], "applies": LIVE})
    for o in doc.get("other") or []:
        if key in o["keys"]:
            out.append({"kind": "other", "name": o["name"], "what": o["what"], "applies": CODE})
    return out


def summarise(ctx, npcs):
    """npc_key -> one table row: the function names grouped into Shop / Teleports / Quests / Functions / Switches."""
    keys = sorted({n["npc_key"] for n in npcs if n.get("npc_key")})
    doc = code()
    routes = _routes(ctx, keys)
    quests = _quest_refs(ctx, keys)
    tele_rows = _keys_in(ctx, "npc_teleport_menu", keys) | _keys_in(ctx, "npc_teleport_overrides", keys)
    out = {}
    for k in keys:
        fns = _code_functions(k, doc)
        names, shop, tele, switches = [], [], [], []
        for f in fns:
            if f["name"] in names or f["name"] in shop:
                continue
            if f["kind"] == "shop":
                shop.append(f["name"])
            elif f["kind"] == "teleport":
                tele.append("%d buttons" % len(f["buttons"]))
            else:
                names.append(f["name"])
            switches += f.get("switches") or []
        for r in routes.get(k, []):
            w = BEHAVIOUR_WORDS.get(r["behavior"]) or type_words(r["dialog_index"])
            if r["behavior"] in TELEPORT_BEHAVIOURS:
                if not tele:
                    tele.append(w)
            elif w not in names:
                names.append(w)
        if k in tele_rows and not tele:
            tele.append("edited menu")
        q = quests.get(k, [])
        gives = len({x["quest"] for x in q if x["role"] == "giver"})
        takes = len({x["quest"] for x in q if x["role"] == "responder"})
        out[k] = {"shop": ", ".join(shop), "teleport": ", ".join(tele),
                  "quests": "%d / %d" % (gives, takes) if gives or takes else "",
                  "functions": ", ".join(names), "switches": len(set(switches)),
                  "count": len(shop) + len(tele) + len(names) + (1 if gives or takes else 0)}
    return out


@hub.layer("npc_functions")
def layer(ctx, mid, base):
    """Map payload part: npc_key -> {shop, teleport, quests, functions, switches, count} for the NPC table."""
    gm = [n for n in base.get("gm_npcs") or [] if n.get("npc_key")]
    npcs = list(base.get("npcs") or []) + gm
    cat = ctx.catalog
    return {"by_key": summarise(ctx, npcs), "built": bool(code()),
            "gm": [{"id": n.get("id"), "npc_key": n["npc_key"], "x": n.get("pos_x"), "z": n.get("pos_z"), "gm": True,
                    "enabled": n.get("enabled", True), "name": cat.name("npc", n["npc_key"]) or n.get("name") or n["npc_key"]}
                   for n in gm]}


# ------------------------------------------------------------------------------------------------- one NPC
def _switch_rows(ctx, keys):
    if not keys:
        return []
    return W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('key', rate_key, 'value', value, 'min', min_value, 'max', "
                     "max_value, 'step', step, 'label', label, 'unit', unit, 'description', description) ORDER BY sort_order, "
                     "rate_key), '[]') FROM server_rates WHERE rate_key = ANY(%s::text[]))"
                % common.lit("{" + ",".join(sorted(set(keys))) + "}")) or []


def _quest_details(ctx, refs):
    from . import skills as SK
    server = (SK.quest_rules() or {}).get("quests") or {}
    ids = sorted({r["quest"] for r in refs if r["quest"] is not None})
    over = {}
    if ids:
        over = W._q(ctx, "(SELECT coalesce(json_object_agg(quest_id, json_build_object('exp', experience, 'tp', talent_points, "
                         "'silver', silver, 'gold', gold)), '{}') FROM quest_reward_values WHERE quest_id = ANY(%s::int[]))"
                    % common.lit("{" + ",".join(str(i) for i in ids) + "}")) or {}
    roles = {}
    for r in refs:
        roles.setdefault(r["quest"], set()).add(r["role"])
    out = []
    for qid in ids:
        srv = server.get(str(qid)) or {}
        try:
            e = common.CATALOG.entry("quest", qid)
        except Exception:        # noqa: BLE001 - a quest the client does not list
            e = {}
        out.append({"id": qid, "title": e.get("title") or "quest %d" % qid,
                    "gives": "giver" in roles[qid], "takes": "responder" in roles[qid],
                    "min": srv.get("minlv", e.get("min_level")), "max": srv.get("maxlv", e.get("max_level")),
                    "server": bool(srv), "daily": bool(srv.get("daily")),
                    "base": {k: srv.get(k) for k in ("exp", "tp", "silver", "gold")} if srv else None,
                    "override": over.get(str(qid)), "editable": qid > 0})
    return out


def _greeting(ctx, key):
    return W._q(ctx, "(SELECT to_jsonb(t) FROM npc_dialogue_texts t WHERE t.npc_key = %s AND t.revision = "
                     "(SELECT revision FROM npc_dialogue_publication WHERE family = 'npc-dialogues'))" % common.lit(key))


def _route_details(key, routes):
    doc = MENU.menu_data()
    out = []
    for r in routes:
        page = MENU.page(doc, r["dialog_index"], r["subs"], extra=MENU.extensions(key, r["behavior"])) if doc else None
        out.append({"kind": "route", "name": (BEHAVIOUR_WORDS.get(r["behavior"]) or type_words(r["dialog_index"])) + " page",
                    "dialog_index": r["dialog_index"], "behavior": r["behavior"], "profile": r["profile"], "subs": r["subs"],
                    "options": [{"sub": o["sub"], "label": (o.get("label") or {}).get("text"), "key": (o.get("label") or {}).get("key")}
                                for o in (page or {}).get("options") or []],
                    "applies": RESTART, "words_apply": CLIENT,
                    "teleport": r["behavior"] in TELEPORT_BEHAVIOURS})
    return out


def _option_words(fn, menu):
    doc = MENU.menu_data()
    if not doc or fn is None:
        return []
    page = MENU.page(doc, fn, menu)
    return [{"sub": o["sub"], "label": (o.get("label") or {}).get("text"), "key": (o.get("label") or {}).get("key")}
            for o in page.get("options") or []]


def detail(ctx, key, mid):
    doc = code()
    live = content(ctx)
    npc = None
    if mid is not None:
        npc = W._q(ctx, """(SELECT to_jsonb(x) FROM (SELECT d.npc_key, d.map_id, d.pos_x AS x, d.pos_z AS z, d.template_key
            FROM npc_spawn_definitions d JOIN npc_content_publication p ON p.family = 'npcs' AND p.revision = d.revision
            WHERE d.npc_key = %s AND d.map_id = %d LIMIT 1) x)""" % (common.lit(key), mid))
    gm = W._q(ctx, "(SELECT coalesce(json_agg(to_jsonb(g) ORDER BY g.id), '[]') FROM gm_npc_spawns g WHERE g.npc_key = %s%s)"
              % (common.lit(key), "" if mid is None else " AND g.map_id = %d" % mid)) or []
    fns = []
    greet = _greeting(ctx, key)
    fns.append({"kind": "greeting", "name": "Greeting", "applies": RESTART, "text": greet,
                "note": None if greet else "This NPC has no published greeting text."})
    routes = _route_details(key, _routes(ctx, [key]).get(key, []))
    fns += routes
    code_fns = _code_functions(key, doc)
    for f in code_fns:
        if f["kind"] == "scripted":
            f["options"] = _option_words(f.get("fn"), f.get("menu") or [])
        fns.append(f)
    # Shops: the compiled list from the running server when connected, else the client catalogue (display only).
    for f in fns:
        if f["kind"] != "shop":
            continue
        svc = f["service"]
        f["override"] = W._q(ctx, "(SELECT coalesce(json_agg(to_jsonb(o) ORDER BY position), '[]') FROM npc_shop_overrides o "
                                  "WHERE service = %s)" % common.lit(svc)) or []
        f["version"] = W._version(ctx, [("npc_shop_overrides", "service = %s" % common.lit(svc), "position")])
        f["editable_here"] = bool(live and svc in (live.get("shops") or []))
        f["compiled"] = None
        if f["editable_here"]:
            from . import npcs as NP
            try:
                st, rows = common._http("GET", common.mgmt_port(ctx.app), "/npc-content/shop/" + svc, timeout=8.0)
            except Exception:    # noqa: BLE001 - shown as not connected for this shop
                st, rows = 0, None
            if st == 200 and isinstance(rows, list):
                cur = NP.shop_currency(svc, rows)
                for r in rows:
                    r["charges"] = NP.row_currency(cur, r.get("item"), r.get("category"), edited=False, compiled_byte=r.get("currency"))
                f["compiled"], f["currency"] = rows, cur
            else:
                f["editable_here"] = False
        shelf = catalogue_shelf(svc)
        f["catalogue"] = {"count": len(shelf.get("entries") or []), "currency": shelf.get("currency"),
                          "entries": (shelf.get("entries") or [])[:400]} if shelf else None
    # Teleports: compiled buttons (code) + the live menu rows; the running server adds the battlefield ones.
    tele_rows = []
    try:
        tele_rows = W._q(ctx, "(SELECT coalesce(json_agg(to_jsonb(r) ORDER BY position, sub_id), '[]') FROM npc_teleport_menu r "
                              "WHERE npc_key = %s)" % common.lit(key)) or []
    except Exception:            # noqa: BLE001 - no menu table before the B22 server
        tele_rows = []
    tele_over = W._q(ctx, "(SELECT coalesce(json_agg(to_jsonb(o) ORDER BY sub_id), '[]') FROM npc_teleport_overrides o "
                          "WHERE npc_key = %s)" % common.lit(key)) or []
    live_buttons = [t for t in (live or {}).get("teleports") or [] if t.get("npc") == key]
    menu_npcs = {n.get("npc") for n in (((live or {}).get("teleport_menus") or {}).get("npcs") or [])}
    tele = next((f for f in fns if f["kind"] == "teleport"), None)
    if tele_rows or tele_over or live_buttons or any(r.get("teleport") for r in routes):
        if not tele:
            tele = {"kind": "teleport", "name": "Teleporter", "buttons": [], "applies": LIVE}
            fns.append(tele)
        for b in tele.get("buttons") or []:
            b["target_name"] = W._map_name(ctx, int(b["target_map"])) if b.get("target_map") is not None else None
        for o in tele_over:
            o["target_name"] = W._map_name(ctx, int(o["target_map_id"]))
        tele.update(menu_rows=tele_rows, overrides=tele_over, live_buttons=live_buttons,
                    menu_editable=key in menu_npcs, button_editable=bool(live_buttons))
    refs = _quest_refs(ctx, [key]).get(key, [])
    if refs:
        fns.append({"kind": "quests", "name": "Quests", "applies": RESTART, "quests": _quest_details(ctx, refs)})
    for g in gm:
        if g.get("dialogue_key"):
            fns.append({"kind": "gm_dialogue", "name": "GM dialogue", "dialogue_key": g["dialogue_key"], "applies": RESTART})
    try:                                 # option words already changed in the client-text draft show as drafted
        drafted = (MENU.read_draft(ctx)[0] or {}).get("labels") or {}
    except Exception:            # noqa: BLE001 - no draft yet
        drafted = {}
    for f in fns:
        for o in f.get("options") or []:
            if o.get("key") in drafted:
                o.update(label=drafted[o["key"]], drafted=True)
    switches = sorted({s for f in fns for s in f.get("switches") or []})
    rows = _switch_rows(ctx, switches)
    for r in rows:                       # how each switch reaches players (B10 catalogue, baked into the data file)
        r["applies"] = (doc.get("switch_applies") or {}).get(r["key"]) or LIVE
    if not any(f["kind"] not in ("greeting",) for f in fns):
        fns.append({"kind": "none", "name": "No function", "applies": CODE,
                    "note": "Clicking this NPC shows its greeting only. A new function needs a server change."})
    try:
        name = ctx.catalog.name("npc", key)
    except Exception:            # noqa: BLE001
        name = None
    maps = []
    if tele and tele.get("menu_editable"):
        maps = [{"map_id": int(r["map_id"]), "name": W._map_name(ctx, int(r["map_id"])), "scene": r["scene"]}
                for r in W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('map_id', map_id, 'scene', scene_key) "
                                   "ORDER BY map_id), '[]') FROM map_templates)") or []]
    return {"key": key, "name": name or key, "map": mid, "npc": npc, "maps": maps, "gm": gm, "functions": fns, "switches": rows,
            "connected": live is not None, "mgmt": bool(common.mgmt_port(ctx.app)), "code_built": bool(doc),
            "rules": doc.get("scripted_rules") or [],
            "not_connected": None if live is not None else
            "The game server is not connected, so shop lists and teleport buttons are shown from the catalogue and cannot be "
            "saved here. Everything else works."}


@hub.M.get("npc/detail")
def npc_detail(ctx):
    """GET /api/m/hub/npc/detail?key=<npc_key>&map=<id> - every function of one NPC (see the file comment)."""
    key = ctx.q("key")
    if not key:
        return {"key": None, "functions": [], "note": "Pick an NPC (key=...)."}
    key = W._text(key, "NPC", 96, rx=r"^[A-Za-z0-9_]+$")
    mid = ctx.q("map")
    mid = W._int(mid, 0, 255, "map") if mid not in (None, "") else None
    return detail(ctx, key, mid)
