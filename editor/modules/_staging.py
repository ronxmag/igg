"""Staged changes (editor overhaul, Phase 1): store, apply and schedule saves that were staged instead of applied.

How a save is staged (modules/common.py, "staged changes: capture points"): the page sends its normal save request plus
"_stage": {"when": "draft" | "at" | "queue", "at": ISO time}. The route runs every check and version guard up to its
first real write, StageCapture stops it there (nothing is written) and store() keeps the REQUEST, not SQL. Applying
replays the same request through the same route, so every check and the page's version guard run again: if the data
changed since staging, the route answers 409 and the item is marked "changed since staged" instead of being forced.

Three lanes (from the write's "applies"):
  hot      rates, gates, GM powers, game-server calls: live within seconds once applied; may be dated.
  restart  start-up content (loot, quests, GM monsters, curves, Medusa, awards): written when applied, live after the
           next server restart, or at once when the game server offers a hot monster reload for those tables.
           "queue" keeps it for the next zero-player release (the Staged changes page has "Apply queued").
  login    one character (the Character maxer): written when applied, seen at the player's next login.
  client   words the client shows (NPC greetings): written when applied; reaches players only with a client update,
           which still needs the owner's yes.

Storage: <backup_dir>/web-staged/<id>.json, one file per item (the same durable pattern as the change log).
Times are stored in UTC and shown in AEST (Australia/Brisbane, the realm's time).
"""
import datetime
import glob
import json
import os
import threading
import time

from . import common
from .common import Bad, NotFound

ZONE = "Australia/Brisbane"
WHEN = ("draft", "at", "queue")
STATUSES = ("draft", "scheduled", "queued", "applied", "failed", "stale", "cancelled")
OPEN = ("draft", "scheduled", "queued")
TICK_SECONDS = 30
MAX_BODY = 200_000
# table -> the monster content family the game server's hot reload names (POST /monsters/reload, contract proposed
# 25 Nov to the Monster curve session; not confirmed yet). Only families the server says it reloaded count as live.
MONSTER_FAMILY = {"gm_monster_attributes": "attributes", "gm_monster_spawns": "spawns", "gm_monster_spawn_edits": "spawns",
                  "monster_loot_tables": "loot", "monster_loot_rules": "loot", "medusa_monster_rules": "medusa",
                  "medusa_monster_loot_rules": "medusa", "drop_tier_overrides": "tiers", "respawn_tier_overrides": "tiers",
                  "monster_curves": "curves"}       # W27 (monster curve session): public.monster_curves, reloads hot
MONSTER_TABLES = set(MONSTER_FAMILY)
LANE_TEXT = {"hot": "live within seconds once applied",
             "login": "written when applied; the player sees it at the next login (refused while the character is online)", "restart": "live after the next server restart once applied",
             "client": "reaches players with the next client update (needs the owner's yes)"}
_LOCK = threading.RLock()


def utcnow():
    return datetime.datetime.now(datetime.timezone.utc)


def parse_time(v):
    try:
        t = datetime.datetime.fromisoformat(str(v).replace("Z", "+00:00"))
    except ValueError:
        raise Bad("Choose a valid date and time.")
    if t.tzinfo is None:
        raise Bad("The time needs a time zone (the page sends UTC).")
    return t.astimezone(datetime.timezone.utc)


def aest(t):
    try:
        from zoneinfo import ZoneInfo
        return parse_time(t).astimezone(ZoneInfo(ZONE)).strftime("%a %d %b %Y %H:%M AEST")
    except Exception:  # noqa: BLE001 - display only
        return str(t)


def check_request(stage):
    if not isinstance(stage, dict) or stage.get("when") not in WHEN:
        raise Bad("Choose how to stage this save: draft, at a date, or queued for the next release.")
    out = {"when": stage["when"], "note": str(stage.get("note") or "")[:200]}
    if stage["when"] == "at":
        at = parse_time(stage.get("at"))
        if at < utcnow() - datetime.timedelta(minutes=1):
            raise Bad("That time has passed. Choose a time in the future, or 'Apply now'.")
        if at > utcnow() + datetime.timedelta(days=400):
            raise Bad("Choose a time within the next 400 days.")
        out["at"] = at.isoformat(timespec="seconds")
    return out


def _dir(app):
    d = os.path.join(app.a.backup_dir if hasattr(app, "a") else app.backup_dir, "web-staged")
    os.makedirs(d, exist_ok=True)
    return d


def _path(app, sid):
    if not sid or not all(c.isalnum() or c == "-" for c in sid):
        raise NotFound("no staged change %r" % sid)
    return os.path.join(_dir(app), "%s.json" % sid)


def _save(app, item):
    p = _path(app, item["id"])
    tmp = p + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(item, f, indent=1, default=str)
    os.replace(tmp, p)


def load_all(app):
    out = []
    for p in sorted(glob.glob(os.path.join(_dir(app), "*.json"))):
        try:
            with open(p, encoding="utf-8") as f:
                out.append(json.load(f))
        except (OSError, ValueError):
            continue
    return out


def get(app, sid):
    try:
        with open(_path(app, sid), encoding="utf-8") as f:
            return json.load(f)
    except OSError:
        raise NotFound("no staged change %r" % sid)


def store(app, path, body, req, cap, actor):
    raw = json.dumps(body, default=str)
    if len(raw) > MAX_BODY:
        raise Bad("This save is too large to stage; apply it now instead.")
    when = req["when"]
    if cap.lane == "client" and when == "at":
        when = "draft"       # a client change reaches players only with a client update; a date does not apply
    status = {"draft": "draft", "at": "scheduled", "queue": "queued"}[when]
    now = utcnow()
    item = {"id": "st-" + now.strftime("%Y%m%d-%H%M%S-%f"), "created": now.isoformat(timespec="seconds"),
            "actor": actor or "editor", "module": path.partition("/")[0], "path": path, "body": body,
            "lane": cap.lane, "applies": cap.applies, "kind": cap.kind, "target": cap.target, "action": cap.action,
            "tables": cap.tables, "status": status, "at": req.get("at"), "note": req.get("note", ""), "history": []}
    item["history"].append({"time": item["created"], "what": "staged as %s" % status, "by": item["actor"]})
    with _LOCK:
        _save(app, item)
    return public(item)


def public(item):
    out = {k: v for k, v in item.items() if k != "body"}
    out["lane_text"] = LANE_TEXT.get(item.get("lane"), "")
    out["at_text"] = aest(item["at"]) if item.get("at") else None
    out["monster_content"] = bool(set(item.get("tables") or []) & MONSTER_TABLES)
    return out


def message(item):
    what = item.get("action") or item.get("target") or "this save"
    if item["status"] == "scheduled":
        return "Staged, not applied yet: %s will apply at %s. See Server > Staged changes." % (what, item["at_text"])
    if item["status"] == "queued":
        return "Staged, not applied yet: %s is queued for the next release. See Server > Staged changes." % what
    return "Saved as a draft, not applied: %s. Apply it from Server > Staged changes." % what


def _monster_reload(app, item):
    """After a restart-lane monster change is written: ask the game server to reload monster content at once, when it
    offers that (capability monsterReload). Returns a note for the item's history."""
    port = common.mgmt_port(app)
    if not port:
        return "no game server to reload: live after the next restart"
    try:
        st, doc = common._http("GET", port, "/admin/capabilities", timeout=2.0)
    except Exception as e:  # noqa: BLE001
        return "game server not reachable (%s): live after the next restart" % e
    cap = (doc or {}).get("monsterReload") if isinstance(doc, dict) else None
    if not cap:
        return "this game server cannot reload monsters while running: live after the next restart"
    need = sorted({MONSTER_FAMILY[t] for t in item.get("tables") or [] if t in MONSTER_FAMILY})
    offered = set(cap.get("families") or []) if isinstance(cap, dict) else set()
    missing = [f for f in need if f not in offered]
    if missing:
        return "the game server cannot reload %s while running: live after the next restart" % ", ".join(missing)
    body = {"actor": "web:staged:%s" % (item.get("actor") or "editor")[:40], "reason": (item.get("action") or "")[:200],
            "changeId": item.get("change_id") or item["id"]}
    for attempt in range(2):
        st, doc = common._http("POST", port, "/monsters/reload", body, timeout=30.0)
        if st == 409 and attempt == 0:
            time.sleep(5)
            continue
        break
    if st == 200 and isinstance(doc, dict) and doc.get("ok"):
        done = set(doc.get("families") or [])
        late = [f for f in need if f not in done]
        if late:
            return "the game server reloaded %s but not %s: those are live after the next restart" % (
                ", ".join(sorted(done)) or "nothing", ", ".join(late))
        return "monsters reloaded by the game server (revision %s): live now" % doc.get("revision")
    msg = doc.get("message") if isinstance(doc, dict) else doc
    return "monster reload refused (%s %s): live after the next restart" % (st, str(msg)[:200])


def apply(app, sid, actor=None, reload_monsters=True):
    """Replay a staged save through its route (checks and version guard run again). Returns the public item."""
    with _LOCK:
        item = get(app, sid)
        if item["status"] not in OPEN and item["status"] != "failed":
            raise Bad("This staged change is %s; nothing to apply." % item["status"])
        who = actor or item.get("actor") or "editor"
        prev = getattr(common.ACTOR, "name", None)
        common.ACTOR.name = "%s (staged %s)" % (who, item["id"])
        try:
            status, obj = common.dispatch(app, "POST", item["path"], None, json.loads(json.dumps(item["body"])))
        finally:
            common.ACTOR.name = prev
        t = utcnow().isoformat(timespec="seconds")
        if status == 200:
            ch = (obj or {}).get("change") if isinstance(obj, dict) else None
            item["status"], item["applied"] = "applied", t
            item["change_id"] = (ch or {}).get("id") if isinstance(ch, dict) else None
            note = "applied"
            if item.get("lane") == "restart" and reload_monsters and set(item.get("tables") or []) & MONSTER_TABLES:
                note += "; " + _monster_reload(app, item)
            elif item.get("lane") == "restart":
                note += "; live after the next server restart"
            elif item.get("lane") == "client":
                note += "; reaches players with the next client update"
        elif status == 409:
            item["status"] = "stale"
            note = "not applied: the data changed since this was staged. Open the page, check, and stage it again."
        else:
            item["status"] = "failed"
            note = "not applied: %s" % (obj.get("error") if isinstance(obj, dict) else obj)
        item["history"].append({"time": t, "what": note[:600], "by": who})
        _save(app, item)
        return public(item)


def cancel(app, sid, actor=None):
    with _LOCK:
        item = get(app, sid)
        if item["status"] not in OPEN and item["status"] not in ("failed", "stale"):
            raise Bad("Only an open staged change can be cancelled.")
        item["status"] = "cancelled"
        item["history"].append({"time": utcnow().isoformat(timespec="seconds"), "what": "cancelled", "by": actor or "editor"})
        _save(app, item)
        return public(item)


def reschedule(app, sid, when, at=None, actor=None):
    with _LOCK:
        item = get(app, sid)
        if item["status"] not in OPEN:
            raise Bad("Only an open staged change can be moved.")
        req = check_request({"when": when, "at": at})
        if item.get("lane") == "client" and when == "at":
            raise Bad("A client change has no date: it reaches players with the next client update.")
        item["status"] = {"draft": "draft", "at": "scheduled", "queue": "queued"}[when]
        item["at"] = req.get("at")
        item["history"].append({"time": utcnow().isoformat(timespec="seconds"), "what": "now %s%s" % (
            item["status"], (" for " + aest(item["at"])) if item.get("at") else ""), "by": actor or "editor"})
        _save(app, item)
        return public(item)


def due(app, now=None):
    now = now or utcnow()
    return [i for i in load_all(app) if i.get("status") == "scheduled" and i.get("at") and parse_time(i["at"]) <= now]


class Job:
    """Applies dated items. Runs in the editor process (started next to the event-buff job); a time missed while the
    editor was down is applied on the next start, and its history says how late."""
    def __init__(self):
        self.thread, self.app, self.last, self.error = None, None, None, None

    def ensure(self, app):
        self.app = app
        if self.thread and self.thread.is_alive():
            return
        self.thread = threading.Thread(target=self._run, name="staged-changes", daemon=True)
        self.thread.start()

    def tick(self):
        out = []
        for item in due(self.app):
            late = (utcnow() - parse_time(item["at"])).total_seconds()
            r = apply(self.app, item["id"], actor=item.get("actor"))
            if late > 120:
                with _LOCK:
                    it = get(self.app, item["id"])
                    it["history"].append({"time": utcnow().isoformat(timespec="seconds"),
                                          "what": "applied %d minutes after its time (the editor was not running)" % (late // 60),
                                          "by": "staged-changes job"})
                    _save(self.app, it)
            out.append(r)
        self.last = utcnow().isoformat(timespec="seconds")
        return out

    def _run(self):
        while True:
            try:
                self.tick()
                self.error = None
            except Exception as e:  # noqa: BLE001 - keep the job alive; the page shows the error
                self.error = str(e)[:300]
            time.sleep(TICK_SECONDS)


JOB = Job()
