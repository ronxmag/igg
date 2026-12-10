"""IG2 System alerts (the admin: "a customisable system alert ... show what currently shows and a huge list of options to filter
on and off. Do not apply any changes yet, I will use the tool to decide").

Every announcement the game server sends today (where it shows, its colour, who gets it, the switches that already steer
it) and a catalogue of NEW alerts that are all off. The catalogue is data/system_alerts_catalog.json, an identical copy of
the server's embedded server/src/Godswar.Server/Application/SystemAlerts/system-alerts.json (tests check it).

Saving writes one row of public.system_alert_settings (server migration 249) and asks the game server to reload
(POST /system-alerts/reload; it also polls every 10 s). NO ROW = TODAY'S BEHAVIOUR: opening this page writes nothing, and
"Back to today" deletes the alert's row. The switches that already exist (board.*, event.world_boss_notice ...) stay in
Server rates: the page shows them and the browser saves them through the rates module (rates/save).
"""
import json
import os
import re

from . import common, world as W
from .common import Bad, NotFound, lit

M = common.module(
    "system_alerts", "System alerts", icon={"sprite": 684}, order=15, status="ready", needs_character=False, parent="server",
    description="Which announcements players see, and where: the pop-up in the top middle, the board above the chat box, or the "
                "chat box. Nothing changes until you save.")

TABLE = "system_alert_settings"
CATALOG_PATH = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "data", "system_alerts_catalog.json")
CHANNELS = ["centre", "board", "chat"]
COLOURS = ["yellow", "red", "green"]
RECIPIENTS = ["everyone", "faction", "map"]
LIMITS_ID = "new_alert_limits"
TEMPLATE_MAX = 100
TEXT_MAX = 106                       # the coloured pop-up's limit (server SystemAlerts.MaximumTextLength)
PLACEHOLDERS = ["{player}", "{item}", "{quality}", "{attributes}", "{grade}", "{map}", "{level}"]
# Server map id -> name (server TreasureMapPlaces: region names of the maps a world boss or drop can be on).
MAP_NAMES = {0: "Sparta", 1: "Athens", 2: "Athens' Suburb", 3: "Parnitha", 4: "Sparta's Suburb", 5: "Nemea", 8: "Thermopylae",
             11: "Marathon", 12: "Parnitha Port", 13: "Peloponnese", 14: "Nemea Forest", 15: "Derveni", 16: "Argolis",
             17: "Isthmus", 18: "Megara", 19: "Plataea"}
_CATALOG = {}


def catalog():
    """The catalogue (cached by file time)."""
    st = os.stat(CATALOG_PATH)
    if _CATALOG.get("mtime") != st.st_mtime:
        with open(CATALOG_PATH, encoding="utf-8") as f:
            _CATALOG.update(doc=json.load(f), mtime=st.st_mtime)
    return _CATALOG["doc"]


def definitions():
    return {a["id"]: a for a in catalog()["alerts"]}


def parts():
    return [(TABLE, "true", "alert_id")]


def exists(ctx):
    return bool(W._v(ctx, "(SELECT to_regclass('public.%s') IS NOT NULL)" % TABLE))


MISSING = ("The settings table arrives with the game server update that adds System alerts. Until then this page only shows "
           "what each alert does today; nothing can be saved.")


# =========================================================================== validation (mirrors the server's SystemAlerts.Validate)
def _int(v, lo, hi, what):
    if isinstance(v, bool) or not isinstance(v, int) or v < lo or v > hi:
        raise Bad("%s must be a whole number %d-%d" % (what, lo, hi))
    return v


def clean_filters(defn, raw):
    """The filters a new alert may store, checked like the server does. Returns a dict (only non-empty values)."""
    if raw is None:
        return {}
    if not isinstance(raw, dict):
        raise Bad("filters must be an object")
    allowed = set(defn.get("filters") or [])
    out = {}
    for key, value in raw.items():
        family = "levels" if key in ("min_level", "max_level") else key
        if family not in allowed:
            raise Bad("%s has no '%s' filter" % (defn["title"], key))
        if key == "item_ids":
            if not isinstance(value, list) or len(value) > 500:
                raise Bad("the item list must be a list of at most 500 items")
            ids = sorted({_int(v, 1, 2147483647, "an item") for v in value})
            if ids:
                out[key] = ids
        elif key == "kinds":
            if not isinstance(value, list) or any(not isinstance(k, str) or not 0 < len(k) <= 32 for k in value):
                raise Bad("kinds must be a list of item kinds")
            if value:
                out[key] = sorted(set(value))
        elif key == "maps":
            if not isinstance(value, list):
                raise Bad("maps must be a list")
            ids = sorted({_int(v, 0, 255, "a map") for v in value})
            if ids:
                out[key] = ids
        elif key in ("min_quality", "max_quality"):
            # Rarity 1 (Common) is every item, so "at least Common" is no filter (review round 1).
            if value not in (None, 0) and not (key == "min_quality" and value == 1):
                out[key] = _int(value, 1, 20, "Rarity")
        elif key == "min_attributes":
            if value not in (None, 0):
                out[key] = _int(value, 1, 5, "Added attributes")
        elif key in ("min_attribute_level", "min_grade"):
            if value not in (None, 0):
                out[key] = _int(value, 1, 99, "The level")
        elif key in ("min_level", "max_level"):
            if value not in (None, 0):
                out[key] = _int(value, 1, 255, "Player level")
        elif key == "recipients":
            if value not in RECIPIENTS:
                raise Bad("Who sees it must be one of: %s" % ", ".join(RECIPIENTS))
            if value != "everyone":
                out[key] = value
        else:
            raise Bad("unknown filter %r" % key)
    if out.get("max_quality") and out.get("min_quality", 0) > out["max_quality"]:
        raise Bad("the lowest rarity is above the highest")
    if out.get("max_level") and out.get("min_level", 0) > out["max_level"]:
        raise Bad("the lowest player level is above the highest")
    return out


def clean_row(body):
    """(alert_id, values) for the table, or Bad. Mirrors the server's checks so a saved row always loads."""
    if not isinstance(body, dict):
        raise Bad("The request body must be a JSON object.")
    aid = body.get("alert_id")
    if not isinstance(aid, str) or not re.match(r"^[a-z0-9_]{1,48}$", aid):
        raise Bad("alert_id is missing")
    if aid == LIMITS_ID:
        lim = catalog()["limits"]
        per = _int(body.get("per_minute", lim["per_minute"]), 1, lim["per_minute_max"], "Alerts a minute")
        rep = _int(body.get("repeat_seconds", lim["repeat_seconds"]), 0, lim["repeat_seconds_max"], "Seconds before the same line again")
        return aid, {"alert_id": aid, "enabled": True, "channels": None, "colour": None, "template": None,
                     "filters": json.dumps({"per_minute": per, "repeat_seconds": rep}, sort_keys=True)}
    defn = definitions().get(aid)
    if not defn:
        raise NotFound("No alert called %s." % aid)
    group = defn["group"]
    if group not in ("existing", "new"):
        raise Bad("%s cannot be changed here: %s" % (defn["title"], defn.get("fixed_reason") or "see its note"))
    enabled = body.get("enabled")
    if not isinstance(enabled, bool):
        raise Bad("enabled must be true or false")
    channels = body.get("channels")
    allowed = CHANNELS if group == "new" else (defn.get("channels") or [])
    if channels is not None:
        if not isinstance(channels, list) or not channels or any(c not in allowed for c in channels):
            raise Bad("%s can show in: %s" % (defn["title"], ", ".join(allowed) if allowed else "its own place only (on or off)"))
        channels = ",".join(c for c in CHANNELS if c in channels)
    colour = body.get("colour")
    if colour is not None and colour not in COLOURS:
        raise Bad("colour must be yellow, red or green")
    template = body.get("template")
    if template is not None:
        if group != "new":
            raise Bad("%s uses the game's own words" % defn["title"])
        if not isinstance(template, str):
            raise Bad("the text must be text")
        template = template.strip()
        if not 0 < len(template) <= TEMPLATE_MAX or any(c < " " or c > "~" for c in template) or "|" in template:
            raise Bad("the text must be 1-%d plain characters (letters, numbers and punctuation; no colour codes)" % TEMPLATE_MAX)
        if template == defn["defaults"]["template"]:
            template = None
    filters = clean_filters(defn, body.get("filters")) if group == "new" else {}
    if group != "new" and body.get("filters"):
        raise Bad("%s takes no filters" % defn["title"])
    return aid, {"alert_id": aid, "enabled": enabled, "channels": channels, "colour": colour, "template": template,
                 "filters": json.dumps(filters, sort_keys=True)}


def as_today(aid, values):
    """True when the row would change nothing: an existing alert on in today's places, a new alert off with its own
    defaults, or the flood guard at its defaults. Such a save writes no row (and deletes one that is there)."""
    if aid == LIMITS_ID:
        lim = catalog()["limits"]
        return json.loads(values["filters"]) == {"per_minute": lim["per_minute"], "repeat_seconds": lim["repeat_seconds"]}
    defn = definitions()[aid]
    if defn["group"] == "existing":
        return values["enabled"] and values["channels"] is None and values["colour"] is None
    d = defn["defaults"]
    default_filters = {k: v for k, v in (d.get("filters") or {}).items() if k != "item_ids"}
    return (not values["enabled"] and values["template"] is None and values["colour"] is None
            and values["channels"] in (None, ",".join(c for c in CHANNELS if c in d["channels"]))
            and json.loads(values["filters"]) == default_filters)


# =========================================================================== preview text (mirrors the server's Render)
def quality_name(q):
    names = catalog()["quality_names"]
    return names[q] if isinstance(q, int) and 0 < q < len(names) else "quality %s" % q


def plain(text, maximum=TEXT_MAX):
    text = re.sub(r"\|[cC][0-9A-Fa-f]{8}", "", text)
    text = "".join(c if " " <= c <= "~" else "?" for c in text).strip()
    return text if len(text) <= maximum else text[:maximum - 3] + "..."


def render(template, sample):
    out = template
    for key, value in (("{player}", sample.get("player", "Ariadne")), ("{item}", sample.get("item", "Golden Gem")),
                       ("{quality}", quality_name(sample.get("quality", 10))), ("{attributes}", str(sample.get("attributes", 4))),
                       ("{grade}", str(sample.get("grade", 7))), ("{map}", sample.get("map", "Nemea")),
                       ("{level}", str(sample.get("level", 120)))):
        out = out.replace(key, value)
    return plain(out)


# =========================================================================== reads
def _rows(ctx):
    if not exists(ctx):
        return None
    return W._q(ctx, "(SELECT coalesce(json_agg(json_build_object('alert_id', alert_id, 'enabled', enabled, 'channels', channels, "
                     "'colour', colour, 'template', template, 'filters', filters, 'updated_at', updated_at, 'updated_by', updated_by) "
                     "ORDER BY alert_id), '[]') FROM public.%s)" % TABLE) or []


def _switches(ctx, keys):
    if not keys or not W._v(ctx, "(SELECT to_regclass('public.server_rates') IS NOT NULL)"):
        return {}
    got = W._q(ctx, "(SELECT coalesce(json_object_agg(rate_key, json_build_object('value', value, 'default', default_value, "
                    "'label', label, 'description', description)), '{}') FROM public.server_rates WHERE rate_key IN (%s))"
               % ", ".join(lit(k) for k in sorted(keys))) or {}
    for v in got.values():
        v["description"] = common.plain_note(v.get("description") or "")
    return got


def _server(ctx):
    """What the game server has loaded (GET /admin/system-alerts), or why it could not be asked."""
    port = common.mgmt_port(ctx.app)
    if port is None:
        return {"reachable": False, "note": "No game server connection is set up for this editor."}
    try:
        code, doc = common._http("GET", port, "/admin/system-alerts", timeout=2.0)
    except Exception as e:  # noqa: BLE001 - shown on the page
        return {"reachable": False, "note": "The game server did not answer (%s)." % getattr(e, "reason", e)}
    if code == 404:
        return {"reachable": True, "supported": False, "note": "The game server running now is older than System alerts."}
    if code != 200 or not isinstance(doc, dict):
        return {"reachable": True, "supported": False, "note": "The game server answered HTTP %s." % code}
    return {"reachable": True, "supported": True, "revision": doc.get("revision"), "hooks_on": doc.get("hooks_on") or [],
            "last_error": doc.get("last_error") or "", "rows": len(doc.get("settings") or [])}


def _item_names(ctx, ids):
    out = {}
    for i in sorted(ids):
        try:
            out[str(i)] = ctx.catalog.name("item", i) or "Item %s" % i
        except Exception:  # noqa: BLE001 - a missing name shows the number
            out[str(i)] = "Item %s" % i
    return out


def _maps(ctx):
    names = dict(MAP_NAMES)
    try:
        for k, v in (ctx.catalog.file("maps") or {}).items():
            if str(k).isdigit() and 0 <= int(k) <= 255 and isinstance(v, dict) and v.get("name"):
                names.setdefault(int(k), v["name"])
    except Exception:  # noqa: BLE001 - the server's own names are enough
        pass
    return [{"id": k, "name": v} for k, v in sorted(names.items(), key=lambda kv: (kv[1].lower(), kv[0]))]


@M.get("overview")
def overview(ctx):
    ctx.need_rb()
    doc = catalog()
    rows = _rows(ctx)
    have = rows is not None
    stored = {r["alert_id"]: r for r in rows or []}
    keys = {k for a in doc["alerts"] for k in a.get("switches") or []}
    item_ids = set()
    for a in doc["alerts"]:
        item_ids |= set(((a.get("defaults") or {}).get("filters") or {}).get("item_ids") or [])
    for r in rows or []:
        item_ids |= set((r.get("filters") or {}).get("item_ids") or [])
    kinds = []
    if W._v(ctx, "(SELECT to_regclass('public.item_templates') IS NOT NULL)"):
        kinds = W._q(ctx, "(SELECT coalesce(json_agg(k ORDER BY k), '[]') FROM (SELECT DISTINCT kind AS k FROM public.item_templates) s)") or []
    return {
        "catalog": doc,
        "table": have,
        "why_missing": None if have else MISSING,
        "rows": stored,
        "version": W._version(ctx, parts()) if have else None,
        "switches": _switches(ctx, keys),
        "server": _server(ctx),
        "item_names": _item_names(ctx, item_ids),
        "kinds": kinds,
        "maps": _maps(ctx),
        "writable": bool(ctx.rb.writable),
        "applies": "alert_reload",
    }


@M.get("preview")
def preview(ctx):
    """The text a new alert would show, with sample values (no write)."""
    defn = definitions().get(ctx.q("alert_id") or "")
    if not defn or defn["group"] != "new":
        raise NotFound("No new alert called %s." % ctx.q("alert_id"))
    template = ctx.q("template") or defn["defaults"]["template"]
    if len(template) > TEMPLATE_MAX:
        raise Bad("the text is at most %d characters" % TEMPLATE_MAX)
    unknown = [p for p in re.findall(r"\{[a-z]+\}", template) if p not in PLACEHOLDERS]
    return {"text": render(template, {}), "unknown": unknown, "length": len(render(template, {}))}


# =========================================================================== writes
def reload_game(ctx):
    port = common.mgmt_port(ctx.app)
    if port is None:
        return {"ok": False, "message": "Saved. The game server picks it up within about 10 seconds (no direct connection is set up)."}
    try:
        code, result = common._http("POST", port, "/system-alerts/reload", timeout=4)
        if code == 200:
            return {"ok": True, "message": "Saved and live now (the game server reloaded it)."}
        if code == 422 and isinstance(result, dict):
            return {"ok": False, "message": "The game server refused the settings and keeps the last good ones: %s" % result.get("message")}
    except Exception:  # noqa: BLE001 - the write already succeeded
        pass
    return {"ok": False, "message": "Saved. The game server picks it up within about 10 seconds (it did not confirm a reload)."}


def _scope(where):
    return common.scope(TABLE, where, pk=["alert_id"], ignore=["updated_at", "updated_by"])


@M.post("save")
def save(ctx):
    """POST {alert_id, enabled, channels|null, colour|null, template|null, filters{}, version}: one row, then reload."""
    if not exists(ctx):
        raise Bad(MISSING)
    W._need_writable(ctx)
    aid, values = clean_row(ctx.body)
    where = "alert_id = %s" % lit(aid)
    if as_today(aid, values):
        # Review round 1: an unchanged save writes nothing; one that puts an alert back as today removes its row.
        if not W._v(ctx, "(SELECT EXISTS (SELECT 1 FROM public.%s WHERE %s))" % (TABLE, where)):
            return {"ok": True, "nothing": True, "message": "Nothing to save: this is how it works today."}
        return reset(ctx)
    values["updated_by"] = "web:system_alerts"
    stmts = ["LOCK TABLE public.%s IN SHARE ROW EXCLUSIVE MODE" % TABLE,
             W._ver_guard(parts(), (ctx.body or {}).get("version"), "System alerts"),
             W._upsert(TABLE, ["alert_id"], values, touch=True)]
    title = catalog()["limits"]["title"] if aid == LIMITS_ID else definitions()[aid]["title"]
    result = W._write(ctx, [_scope(where)], "System alerts: %s" % title, stmts, [TABLE + ".*"], applies="alert_reload",
                      target="alert %s" % title)
    result["reload"] = reload_game(ctx)
    return result


@M.post("reset")
def reset(ctx):
    """POST {alert_id, version}: delete the row, so the alert is back to today's behaviour (a new alert: off)."""
    if not exists(ctx):
        raise Bad(MISSING)
    W._need_writable(ctx)
    body = ctx.body or {}
    aid = body.get("alert_id")
    if not isinstance(aid, str) or not re.match(r"^[a-z0-9_]{1,48}$", aid):
        raise Bad("alert_id is missing")
    where = "alert_id = %s" % lit(aid)
    if not W._v(ctx, "(SELECT EXISTS (SELECT 1 FROM public.%s WHERE %s))" % (TABLE, where)):
        raise NotFound("This alert is already as today; reload the page.")
    stmts = [W._ver_guard(parts(), body.get("version"), "System alerts"), "DELETE FROM public.%s WHERE %s" % (TABLE, where)]
    title = catalog()["limits"]["title"] if aid == LIMITS_ID else (definitions().get(aid) or {}).get("title", aid)
    result = W._write(ctx, [_scope(where)], "System alerts: %s back to today" % title, stmts, [TABLE + ".*"],
                      applies="alert_reload", target="alert %s" % title)
    result["reload"] = reload_game(ctx)
    return result
