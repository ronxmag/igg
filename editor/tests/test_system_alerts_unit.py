#!/usr/bin/env python3
"""Unit test: the System alerts page (modules/system_alerts.py), no database, no server.
  python3 -I tests/test_system_alerts_unit.py
Checks: the editor's catalogue is an identical copy of the server's embedded one; the page's checks match the server's
(a row the page saves always loads); wording rules; the preview text."""
import json, os, sys

HERE = os.path.dirname(os.path.abspath(__file__))
EDITOR = os.path.dirname(HERE)
sys.path.insert(0, EDITOR)
from modules import system_alerts as S  # noqa: E402
from modules.common import Bad, NotFound  # noqa: E402
from modules import common  # noqa: E402

FAIL = []


def step(msg, ok, detail=""):
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)[:400]))
    if not ok:
        FAIL.append(msg)


def refused(body):
    try:
        S.clean_row(body)
    except (Bad, NotFound) as e:
        return str(e)
    return None


# ---- the catalogue: one source, two copies
server_copy = os.path.join(os.path.dirname(EDITOR), "server", "src", "Godswar.Server", "Application", "SystemAlerts", "system-alerts.json")
if os.path.exists(server_copy):
    with open(server_copy, "rb") as a, open(S.CATALOG_PATH, "rb") as b:
        step("editor catalogue is identical to the server's embedded system-alerts.json", a.read() == b.read())
else:
    print("skip catalogue copy check (no server tree beside this editor)")
cat = S.catalog()
ids = [a["id"] for a in cat["alerts"]]
step("every alert id is unique", len(ids) == len(set(ids)))
groups = {a["group"] for a in cat["alerts"]}
step("groups are existing/new/fixed/elsewhere/reply", groups <= {"existing", "new", "fixed", "elsewhere", "reply"}, groups)
for a in cat["alerts"]:
    if a["group"] == "new":
        d = a["defaults"]
        step("%s: default channels, text and hook" % a["id"], d["channels"] and all(c in S.CHANNELS for c in d["channels"])
             and 0 < len(d["template"]) <= S.TEMPLATE_MAX and a.get("hook"), d)
        step("%s: default text uses known placeholders only" % a["id"],
             all(p in S.PLACEHOLDERS for p in __import__("re").findall(r"\{[a-z]+\}", d["template"])), d["template"])
    else:
        step("%s: today's channel, colour, who and example are written" % a["id"],
             a.get("channel") and a.get("colour") and a.get("recipients") and a.get("example"), a)
    for field in ("title", "today", "trigger"):
        text = a.get(field) or ""
        step("%s.%s is plain owner wording (no ids, no decision codes)" % (a["id"], field),
             text and not __import__("re").search(r"\b(F-\d+|d\d{2,3}|IG2|GENERATED|0x[0-9a-f]+|\.cs\b)", text), text)

# ---- validation mirrors the server
aid, row = S.clean_row({"alert_id": "lottery_hint", "enabled": False})
step("switch an existing alert off", row["enabled"] is False and row["channels"] is None and row["filters"] == "{}", row)
aid, row = S.clean_row({"alert_id": "quest_appraisal", "enabled": True, "channels": ["chat", "board"]})
step("channels are stored in the fixed order", row["channels"] == "board,chat", row)
step("an on/off-only alert cannot be moved", refused({"alert_id": "troy_boss", "enabled": True, "channels": ["board"]}) is not None)
step("the client-built skill book line cannot be moved", refused({"alert_id": "wishing_pool_skill_book", "enabled": True, "channels": ["chat"]}) is not None)
_, row = S.clean_row({"alert_id": "wishing_pool_skill_book", "enabled": False})
step("the skill book line can be switched off", row["enabled"] is False)
step("a GM announcement cannot be changed here", refused({"alert_id": "gm_announce", "enabled": False}) is not None)
step("scheduled notices are edited on their own page", refused({"alert_id": "scheduled_notices", "enabled": False}) is not None)
step("an existing alert keeps the game's own words", refused({"alert_id": "marriage", "enabled": True, "template": "x"}) is not None)
step("an existing alert takes no filters", refused({"alert_id": "marriage", "enabled": True, "filters": {"maps": [1]}}) is not None)
step("an unknown alert", refused({"alert_id": "nope", "enabled": True}) is not None)
step("enabled must be true or false", refused({"alert_id": "marriage", "enabled": "yes"}) is not None)
step("an unknown colour", refused({"alert_id": "hera_labyrinth", "enabled": True, "channels": ["centre"], "colour": "blue"}) is not None)
_, row = S.clean_row({"alert_id": "drop_golden_gem", "enabled": True, "channels": ["board"], "template": "{player} found a {item}!", "filters": {}})
step("a new alert with its default text stores no text", row["template"] is None, row)
_, row = S.clean_row({"alert_id": "drop_rare_item", "enabled": True, "channels": ["board", "centre"], "colour": "green",
                      "template": "{player} got {item} ({quality})", "filters": {"kinds": ["weapon", "ring"], "min_quality": 7,
                                                                                  "maps": [5, 5, 3], "min_level": 50, "max_level": 120,
                                                                                  "recipients": "faction", "item_ids": [4259]}})
f = json.loads(row["filters"])
step("filters are cleaned (sorted, de-duplicated)", f == {"item_ids": [4259], "kinds": ["ring", "weapon"], "maps": [3, 5],
                                                         "max_level": 120, "min_level": 50, "min_quality": 7, "recipients": "faction"}, f)
step("a preset item list cannot be replaced", refused({"alert_id": "drop_god_gem", "enabled": True, "filters": {"item_ids": [1]}}) is not None)
step("a filter the alert does not offer", refused({"alert_id": "drop_golden_gem", "enabled": True, "filters": {"kinds": ["weapon"]}}) is not None)
step("rarity above 20", refused({"alert_id": "drop_rare_item", "enabled": True, "filters": {"min_quality": 21}}) is not None)
step("levels the wrong way round", refused({"alert_id": "drop_rare_item", "enabled": True, "filters": {"min_level": 90, "max_level": 80}}) is not None)
step("colour codes in the text", refused({"alert_id": "drop_rare_item", "enabled": True, "template": "|cFFFF0000red"}) is not None)
step("text over 100 characters", refused({"alert_id": "drop_rare_item", "enabled": True, "template": "x" * 101}) is not None)
step("unknown recipients", refused({"alert_id": "drop_rare_item", "enabled": True, "filters": {"recipients": "guild"}}) is not None)
_, row = S.clean_row({"alert_id": "new_alert_limits", "per_minute": 3, "repeat_seconds": 120})
step("flood guard row", json.loads(row["filters"]) == {"per_minute": 3, "repeat_seconds": 120}, row)
step("flood guard of 0 a minute refused", refused({"alert_id": "new_alert_limits", "per_minute": 0}) is not None)

# ---- review round 1
_, row = S.clean_row({"alert_id": "drop_rare_item", "enabled": True, "filters": {"min_quality": 1}})
step("rarity at least Common is no filter (not stored)", json.loads(row["filters"]) == {}, row)
for body, same in (({"alert_id": "marriage", "enabled": True}, True), ({"alert_id": "marriage", "enabled": False}, False),
                   ({"alert_id": "marriage", "enabled": True, "channels": ["board"]}, False),
                   ({"alert_id": "drop_four_attributes", "enabled": False, "channels": ["board"], "filters": {"min_attributes": 4}}, True),
                   ({"alert_id": "drop_four_attributes", "enabled": False, "channels": ["board"], "filters": {}}, False),
                   ({"alert_id": "drop_golden_gem", "enabled": True, "channels": ["board"]}, False),
                   ({"alert_id": "new_alert_limits", "per_minute": 6, "repeat_seconds": 60}, True)):
    aid, values = S.clean_row(body)
    step("unchanged save writes nothing: %s -> %s" % (body, same), S.as_today(aid, values) is same)
step("no raw keys: every switch and kind has a plain name",
     all(k in cat["switch_names"] for a in cat["alerts"] for k in a.get("switches") or []) and
     {"consume item", "mountsoul", "weapon"} <= set(cat["kind_names"]))
step("the reload chip says about 10 seconds", common.APPLIES_TEXT.get("alert_reload") == "applies within about 10 seconds")

# ---- preview
step("preview fills the placeholders", S.render("{player} forged {item} to {quality}!", {}) == "Ariadne forged Golden Gem to Mystic!",
     S.render("{player} forged {item} to {quality}!", {}))
step("preview strips colour codes", S.plain("|cffDC143C'Heir'|cFFFFFFFF won") == "'Heir' won")
step("preview cuts long text", len(S.plain("a" * 300)) == S.TEXT_MAX)

# ---- the module stages like the other hot settings
step("System alerts saves can be staged", "system_alerts" in common.STAGEABLE)
step("the settings table has a write rule (hot)", common.GLOSSARY.rules("system_alert_settings").get("applies") == "alert_reload")

print("ALL OK" if not FAIL else "%d FAILED" % len(FAIL))
sys.exit(1 if FAIL else 0)
