"""modules/world.py - the "World & content" editor. Contract: ../MODULES.md. Owned by the world module task: only this
file, static/modules/world.js and static/modules/world.css change for it.

What it edits, and when the game sees it (schema/WRITE-RULES.md s.3 and s.5):

  * Monster loot (monster_loot_tables / monster_loot_rules), Medusa Island rules (medusa_monster_rules,
    medusa_monster_loot_rules, medusa_completion_reward_rules, medusa_reward_title_definitions), GM monster
    placements and stat overrides (gm_monster_spawns / _spawn_edits / _attributes), GM NPCs and their dialogue
    (gm_npc_spawns / gm_npc_dialogues / _pages / _buttons), quest reward overrides (quest_reward_values /
    quest_reward_slots): START-UP content. The running server keeps the snapshot it read at start-up, so a change
    applies after "gw251 restart". A malformed row makes the NEXT start-up throw (the snapshot constructors in
    src/Godswar.Server validate every row), so every write here re-runs the same validation as SQL before COMMIT
    (CHECKS below; also run again on Undo) and GET /api/m/world/preflight runs all of them read-only.
  * Dungeon entry limits (legacy_instance_settings: Atlantis, Wonderland, Harbor Attack; medusa_instance_settings):
    read at each use -> applies at the next entry ("now").
  * EXP events: character_experience_modifiers rows (one per character, kind EVENT_KIND, source "gm-event:<name>").
    Offline characters only (write rule: the client keeps the old buff icon until relog); online characters are
    listed as skipped and get the event when it is applied again after they log out.
  * Event gifts: an item, Silver, Gold or B-Gold for every character of a group, through the framework's shared save
    path (ctx.bag_item / ctx.set_character_fields): an ONLINE character gets it at once through the round-2 server
    (the player sees it), an offline one through the guarded database write (next login).
  * Read-only views with the reason: world bosses (published gameplay content), the realm calendar / time zone
    (the realm row is guarded by triggers; change it with gw251 tools), Faction Crier and Online Award balances
    (sealed balance publications; the Online Award is edited by modules/awards.py since 2026-11-05), NPC shops and the Mall
    (the compiled lists; edited through npc_shop_overrides by modules/npcs.py), the global kill-EXP settings
    (edited on the Server rates page).

Every write goes through ctx.rows_write (backup, guarded transaction, change log, Undo) with a version check: each
GET returns a version (md5 of the rows as stored) and each save sends it back; a different version answers 409.
"""
import datetime
import hashlib
import json
import re
import math
import struct
import os
import socket
import threading
import uuid
from pathlib import Path
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError
from decimal import Decimal

from . import common
from .common import Bad, Refused, NotFound, lit, ident

M = common.module(
    "world", "World overview",
    icon={"sprite": 696},          # catalog-icons.png tile
    order=60,
    status="ready",
    description="The start-up check, what waits for a server restart, and every World section with its counts.",
    needs_character=False,
)

LOOT_CLIENT_MAX = 8            # POINTS-AUDIT: the Origin client's loot window shows at most 8 drops
LOOT_RULES_MAX = 32            # MonsterLootContentSnapshot: loot_index 0..31
QUEST_SLOTS = 8                # QuestRewardContentSnapshot.MaximumRewardSlots
GM_OBJECT_FIRST, GM_OBJECT_LAST = 46_000, 49_999      # tools/Godswar.LootTool MonsterStore.FirstGmObjectId..Last
GM_MONSTER_MAX, GM_NPC_MAX = 20_000, 2_000            # MonsterOverrideSnapshot / GmNpcOverrideSnapshot.MaximumSpawns
EVENT_KIND = 200               # character_experience_modifiers.kind for editor EXP events: not used by the server
                               # (ExperienceBoostKinds 14,20,22-25,100,101,1008-1010), so no potion or weekend claim
                               # overwrites it; AffectsFighter(200) = true (fighter EXP only)
EVENT_PREFIX = "gm-event:"
EVENT_STATUSES = [511, 1007, 508, 586, 512, 585]      # EXP buffs the client knows (icon + its own tooltip text)
INT_MAX = 2_147_483_647
# appearance packet offsets (tools/Godswar.LootTool MonsterStore.cs BuildPacket)
P_OBJECT, P_LEVEL, P_CUR_HP, P_MAX_HP, P_X, P_Z, P_FACING = 8, 12, 20, 24, 28, 36, 40
DEFAULT_FUNCTION_FLAG = 85     # NpcDialogueStore.DefaultFunctionFlag: the client's unused Set_NpcFun_Text slot
INSTANCE_NAMES = {1: "Atlantis", 2: "Wonderland", 3: "Harbor Attack", 10: "Training Ground"}
DIFFICULTY = {1: "Normal", 2: "Enhanced", 3: "Mythic"}   # the game's names (server MedusaIslandEncounterPolicy)
REWARD_KIND = {1: "Not finished: score at least", 2: "Finished within (seconds)"}
STAT_COLS = ["level", "current_health", "maximum_health", "physical_attack", "magic_attack", "physical_defense",
             "magic_defense", "hit", "dodge", "critical", "critical_resistance"]
ATTR_COLS = [c for i in range(1, 6) for c in ("attribute%d" % i, "attribute_level%d" % i)]


# =========================================================================== small helpers
def _rb(ctx):
    return ctx.need_rb()


def _plain(o):
    """Decimal (psql numerics) -> int / float, so the page gets numbers, not strings."""
    if isinstance(o, Decimal):
        return int(o) if o == o.to_integral_value() and abs(o) < 2 ** 53 and "." not in str(o) else float(o)
    if isinstance(o, list):
        return [_plain(x) for x in o]
    if isinstance(o, dict):
        return {k: _plain(v) for k, v in o.items()}
    return o


def _q(ctx, sql):
    """one read-only SQL expression that yields json (pg.json)."""
    return _plain(_rb(ctx).pg.json(sql))


def _v(ctx, expr):
    """one scalar SQL expression (boolean, number, text) -> Python value."""
    return _plain(_rb(ctx).pg.json("to_jsonb(%s)" % expr))


def _need_writable(ctx):
    rb = _rb(ctx)
    if not rb.writable:
        raise Refused("this editor is read-only for database %s (start it on a copy, or with --live for the live "
                      "database)" % rb.db)
    return rb


def _int(v, lo, hi, what, null=False):
    if v is None or v == "":
        if null:
            return None
        raise Bad("%s is required" % what)
    if isinstance(v, bool):
        raise Bad("%s must be a whole number" % what)
    try:
        f = float(v)
    except (TypeError, ValueError):
        raise Bad("%s must be a whole number (got %r)" % (what, v))
    if f != int(f):
        raise Bad("%s must be a whole number (got %r)" % (what, v))
    n = int(f)
    if (lo is not None and n < lo) or (hi is not None and n > hi):
        raise Bad("%s must be %s..%s (got %s)" % (what, "{:,}".format(lo) if lo is not None else "-",
                                                    "{:,}".format(hi) if hi is not None else "-", "{:,}".format(n)))
    return n


def _float(v, what, lo=-100000.0, hi=100000.0):
    try:
        f = float(v)
    except (TypeError, ValueError):
        raise Bad("%s must be a number" % what)
    if f != f or f in (float("inf"), float("-inf")) or f < lo or f > hi:
        raise Bad("%s must be a finite number %s..%s" % (what, lo, hi))
    return f


def _bool(v, null=False):
    if v is None and null:
        return None
    if isinstance(v, bool):
        return v
    if v in (0, 1, "0", "1", "true", "false"):
        return v in (1, "1", "true")
    if null and v in ("", "null"):
        return None
    raise Bad("expected true / false, got %r" % (v,))


def _text(v, what, maxlen, empty=False, rx=None):
    s = "" if v is None else str(v)
    if s != s.strip():
        s = s.strip()
    if not s and not empty:
        raise Bad("%s must not be empty" % what)
    if len(s) > maxlen:
        raise Bad("%s is at most %d characters" % (what, maxlen))
    if rx and s and not re.match(rx, s):
        raise Bad("%s has characters the game cannot use" % what)
    if "\x00" in s:
        raise Bad("%s contains a NUL byte" % what)
    return s


def _sqltext(s):
    """text for a RAISE message / string literal inside a DO block: no quotes, no % (format placeholders)."""
    return str(s).replace("'", "").replace("%", " pct").replace("\\", "/")[:200]


def _ver_expr(parts):
    """md5 over the rows of every (table, where, order) part, as stored (to_jsonb). The same expression at load
    and at save time, so the page's version proves nothing changed in between."""
    return "md5(%s)" % " || '#' || ".join(
        "coalesce((SELECT string_agg(to_jsonb(t)::text, '|' ORDER BY %s) FROM %s t WHERE %s), '')" % (o, tb, w)
        for tb, w, o in parts)


def _empty_ver(n):
    return hashlib.md5("#".join([""] * n).encode()).hexdigest()


def _ver_guard(parts, version, label):
    """DO-block: 409 (gwadmin-conflict) unless the rows still have the version the page loaded."""
    if not version or not isinstance(version, str) or not re.match(r"^(new|[0-9a-f]{32})$", version):
        raise Bad("version missing: reload the page and try again")
    want = _empty_ver(len(parts)) if version == "new" else version
    return ("DO $gwv$ BEGIN IF %s IS DISTINCT FROM %s THEN RAISE EXCEPTION 'gwadmin-conflict: %s changed since you "
            "opened it (the game server or another edit); reload to see the current values'; END IF; END $gwv$"
            % (_ver_expr(parts), lit(want), _sqltext(label)))


def _version(ctx, parts):
    return _v(ctx, _ver_expr(parts))


# =========================================================================== start-up validation (SQL)
# Each check is a SELECT of problem texts; the same SQL runs as a guard before COMMIT (and on Undo) and in /preflight.
def _attr_check(table, keyexpr):
    return ("SELECT '%s ' || %s || ': append attribute ' || v.a || ' does not exist (item_attribute_templates)' "
            "FROM %s r CROSS JOIN LATERAL (VALUES (r.attribute1), (r.attribute2), (r.attribute3), (r.attribute4), "
            "(r.attribute5)) v(a) WHERE v.a IS NOT NULL AND NOT EXISTS (SELECT 1 FROM item_attribute_templates x "
            "WHERE x.id = v.a)" % (table.replace("_", " "), keyexpr, table))


CHECKS = {
    "loot": [
        "SELECT 'loot table ' || t.template_key || ' drops up to ' || t.maximum_drops || ' items but has only ' || "
        "coalesce(n.c, 0) || ' enabled drop rules (the server refuses to start)' FROM monster_loot_tables t LEFT JOIN "
        "(SELECT template_key, count(*) AS c FROM monster_loot_rules WHERE enabled GROUP BY template_key) n "
        "ON n.template_key = t.template_key WHERE t.enabled AND coalesce(n.c, 0) < t.maximum_drops",
        "SELECT 'loot rule ' || template_key || '/' || loot_index || ': item id must be above 0' FROM monster_loot_rules "
        "WHERE item_id <= 0",
        "SELECT 'loot rule ' || template_key || '/' || loot_index || ': quality ' || item_quality || ' is outside 0-20' "
        "FROM monster_loot_rules WHERE item_quality NOT BETWEEN 0 AND 20",
        "SELECT 'loot rule ' || template_key || '/' || loot_index || ': grade ' || item_grade || ' is outside 0-25' "
        "FROM monster_loot_rules WHERE item_grade NOT BETWEEN 0 AND 25",
        _attr_check("monster_loot_rules", "r.template_key || '/' || r.loot_index"),
    ],
    "medusa": [
        "SELECT 'Medusa monster ' || difficulty || '/' || template_alias || ' is disabled: the server needs every "
        "difficulty and monster exactly once' FROM medusa_monster_rules WHERE NOT enabled",
        "SELECT 'Medusa monster ' || a.template_alias || ' is missing for difficulty ' || d.d FROM (SELECT DISTINCT "
        "template_alias FROM medusa_monster_rules) a CROSS JOIN (VALUES (1), (2), (3)) d(d) WHERE NOT EXISTS (SELECT 1 "
        "FROM medusa_monster_rules m WHERE m.difficulty = d.d AND m.template_alias = a.template_alias)",
        "SELECT 'Medusa rewards difficulty ' || d.d || ': ' || x.msg FROM (VALUES (1), (2), (3)) d(d) CROSS JOIN "
        "LATERAL (SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM medusa_completion_reward_rules r WHERE r.difficulty = d.d "
        "AND r.reward_kind = 1 AND r.threshold = 0) THEN 'the not-finished list must start at score 0' END UNION ALL "
        "SELECT CASE WHEN (SELECT max(threshold) FROM medusa_completion_reward_rules r WHERE r.difficulty = d.d AND "
        "r.reward_kind = 2) IS DISTINCT FROM 2400 THEN 'the finished list must end at 2400 seconds' END) x(msg) "
        "WHERE x.msg IS NOT NULL",
        "SELECT 'Medusa rewards difficulty ' || difficulty || ': not-finished honour must not go down as the score "
        "rises (score ' || threshold || ')' FROM (SELECT difficulty, threshold, honor_points, lag(honor_points) OVER "
        "(PARTITION BY difficulty ORDER BY threshold) AS prev FROM medusa_completion_reward_rules WHERE reward_kind = 1) "
        "s WHERE prev IS NOT NULL AND honor_points < prev",
        "SELECT 'Medusa rewards difficulty ' || difficulty || ': finished honour must not go up as the time rises ('"
        " || threshold || ' s)' FROM (SELECT difficulty, threshold, honor_points, lag(honor_points) OVER (PARTITION BY "
        "difficulty ORDER BY threshold) AS prev FROM medusa_completion_reward_rules WHERE reward_kind = 2) s "
        "WHERE prev IS NOT NULL AND honor_points > prev",
        "SELECT 'Medusa loot ' || difficulty || '/' || template_alias || '/' || loot_index || ': item id must be above "
        "0' FROM medusa_monster_loot_rules WHERE item_id <= 0",
    ],
    "gm_monsters": [
        "SELECT 'GM monster spawns: ' || count(*) || ' rows, the server takes at most 20000' FROM gm_monster_spawns "
        "HAVING count(*) > 20000",
    ],
    "gm_npcs": [
        "SELECT 'GM NPC placements: ' || count(*) || ' rows, the server takes at most 2000' FROM gm_npc_spawns "
        "HAVING count(*) > 2000",
        # GmNpcOverrideSnapshot (NPC-PLACEMENT-V2): a key is unique per MAP, so one NPC may stand on several maps
        "SELECT 'GM NPC ' || min(name) || ' is placed ' || count(*) || ' times on map ' || map_id || ' (once per map)' "
        "FROM gm_npc_spawns GROUP BY map_id, npc_key HAVING count(*) > 1",
        "SELECT 'GM dialogue ' || d.dialogue_key || ' has no pages' FROM gm_npc_dialogues d WHERE NOT EXISTS (SELECT "
        "1 FROM gm_npc_dialogue_pages p WHERE p.dialogue_key = d.dialogue_key)",
        "SELECT 'GM dialogue ' || d.dialogue_key || ': the first page ' || d.entry_page || ' does not exist' FROM "
        "gm_npc_dialogues d WHERE EXISTS (SELECT 1 FROM gm_npc_dialogue_pages p WHERE p.dialogue_key = d.dialogue_key) "
        "AND NOT EXISTS (SELECT 1 FROM gm_npc_dialogue_pages p WHERE p.dialogue_key = d.dialogue_key AND p.page_index "
        "= d.entry_page)",
        "SELECT 'GM dialogue ' || b.dialogue_key || ' page ' || b.page_index || ' button ' || b.slot || ' leads to "
        "page ' || b.next_page_index || ', which does not exist' FROM gm_npc_dialogue_buttons b WHERE "
        "b.next_page_index IS NOT NULL AND NOT EXISTS (SELECT 1 FROM gm_npc_dialogue_pages p WHERE p.dialogue_key = "
        "b.dialogue_key AND p.page_index = b.next_page_index)",
    ],
    "quests": [
        "SELECT 'quest ' || quest_id || ' reward slot ' || slot_index || ': item id must be above 0' FROM "
        "quest_reward_slots WHERE item_id <= 0",
        "SELECT 'quest ' || quest_id || ' reward slot ' || slot_index || ': quality ' || item_quality || ' is outside "
        "0-20' FROM quest_reward_slots WHERE item_quality NOT BETWEEN 0 AND 20",
        "SELECT 'quest ' || quest_id || ' reward slot ' || slot_index || ': grade ' || item_grade || ' is outside "
        "0-25' FROM quest_reward_slots WHERE item_grade NOT BETWEEN 0 AND 25",
        _attr_check("quest_reward_slots", "r.quest_id || '/' || r.slot_index"),
    ],
    "events": [
        "SELECT 'EXP boost of character ' || character_id || ' kind ' || kind || ' is invalid (status, kind, bonus, "
        "priority or source)' FROM character_experience_modifiers WHERE status_id <= 0 OR kind <= 0 OR "
        "bonus_basis_points < 0 OR priority < 0 OR length(source) > 160",
    ],
}
FAMILY_TEXT = {"loot": "Monster loot", "medusa": "Medusa Island", "gm_monsters": "GM monsters", "gm_npcs": "GM NPCs",
               "quests": "Quest rewards", "events": "EXP boosts"}


def _guard(family):
    """DO-block that RAISEs the first problems of a family (runs before COMMIT and again on Undo)."""
    sel = " UNION ALL ".join("(%s)" % s for s in CHECKS[family])
    return ("DO $gwc$ DECLARE bad text; BEGIN SELECT string_agg(x, '; ') INTO bad FROM (SELECT x FROM (%s) q(x) "
            "LIMIT 5) z; IF bad IS NOT NULL THEN RAISE EXCEPTION 'gwadmin: %s would fail at the next server start: "
            "%%. Nothing written.', bad; END IF; END $gwc$;" % (sel, FAMILY_TEXT[family]))


def _problems(ctx, family):
    sel = " UNION ALL ".join("(%s)" % s for s in CHECKS[family])
    return _q(ctx, "(SELECT coalesce(json_agg(x), '[]') FROM (SELECT x FROM (%s) q(x) LIMIT 50) z)" % sel)


# =========================================================================== catalogue / item helpers
def _item(ctx, pid, what="item"):
    pid = _int(pid, 1, INT_MAX, what)
    meta = _rb(ctx).item_meta(pid)
    if not meta["server"]:
        raise Bad("%s %d is not an item template of this server" % (what, pid))
    common.refuse_ungrantable(pid)
    if not meta["client"]:
        raise Bad("%s %s (#%d) is not in the Origin client: players would see an empty or broken item" % (
            what, meta["name"], pid))
    return pid, meta


def _attrs(ctx, rows):
    """[{id, level}] x up to 5 -> {attribute1: id, attribute_level1: level, ...} (empty slot = NULL, never 0)."""
    cat = _rb(ctx).cat()["attributes"]
    out = {c: None for c in ATTR_COLS}
    rows = list(rows or [])
    if len(rows) > 5:
        raise Bad("at most 5 append attributes")
    n = 0
    for r in rows:
        if not r or r.get("id") in (None, ""):
            continue
        n += 1
        aid = _int(r.get("id"), 0, 32767, "append attribute")
        a = cat.get(str(aid))
        if not a:
            raise Bad("append attribute %d does not exist on this server" % aid)
        mx = a.get("max") or 32767
        lvl = _int(r.get("level"), 1, mx, "level of append attribute %s" % (a.get("key") or aid), null=True)
        out["attribute%d" % n], out["attribute_level%d" % n] = aid, lvl
    return out


def _grant(ctx, r, what):
    """quality / grade / attributes of a granted item (loot rule, quest slot)."""
    q = _int(r.get("item_quality"), 0, 20, "%s quality" % what, null=True)
    g = _int(r.get("item_grade"), 0, 25, "%s grade" % what, null=True)
    d = {"item_quality": q, "item_grade": g}
    d.update(_attrs(ctx, r.get("attributes")))
    return d


def _monster_known(ctx, key):
    return bool(_v(ctx, "(SELECT EXISTS (SELECT 1 FROM monster_templates WHERE template_key = %s))" % lit(key)))


def _upsert(table, pk, values, touch=True):
    cols = list(values)
    sets = ["%s = EXCLUDED.%s" % (ident(c), ident(c)) for c in cols if c not in pk]
    if touch:
        sets.append("updated_at = now()")
    return "%s ON CONFLICT (%s) DO %s" % (common.insert_sql(table, values), ", ".join(ident(c) for c in pk),
                                          ("UPDATE SET " + ", ".join(sets)) if sets else "NOTHING")


def _update(table, where, vals, touch="now()"):
    """UPDATE <table> SET col = lit, ... [, updated_at = now()] WHERE <where dict> (no revision counters: content tables)."""
    sets = ["%s = %s" % (ident(c), lit(v)) for c, v in vals.items()]
    if touch:
        sets.append("updated_at = %s" % touch)
    return "UPDATE %s SET %s WHERE %s" % (table, ", ".join(sets), common.where_sql(where))


def _write(ctx, scope_list, action, stmts, fields, guard=(), applies=None, target="", advanced=False, lock_cids=()):
    _need_writable(ctx)
    r = ctx.rows_write(scope_list, action, lambda before: stmts, fields=fields, guard_sql=[_guard(g) for g in guard],
                       applies=applies, target=target, advanced=advanced, lock_cids=lock_cids)
    r["ok"] = True
    return r


# =========================================================================== overview + restart helper + preflight
@M.get("overview")
def overview(ctx):
    rb = _rb(ctx)
    counts = _q(ctx, """json_build_object(
        'loot_tables', (SELECT count(*) FROM monster_loot_tables), 'loot_rules', (SELECT count(*) FROM monster_loot_rules),
        'medusa_monsters', (SELECT count(*) FROM medusa_monster_rules), 'medusa_loot', (SELECT count(*) FROM medusa_monster_loot_rules),
        'gm_monster_spawns', (SELECT count(*) FROM gm_monster_spawns), 'gm_monster_edits', (SELECT count(*) FROM gm_monster_spawn_edits),
        'gm_monster_attributes', (SELECT count(*) FROM gm_monster_attributes), 'gm_npc_spawns', (SELECT count(*) FROM gm_npc_spawns),
        'gm_dialogues', (SELECT count(*) FROM gm_npc_dialogues), 'quest_values', (SELECT count(*) FROM quest_reward_values),
        'quest_slots', (SELECT count(DISTINCT quest_id) FROM quest_reward_slots),
        'exp_events', (SELECT count(DISTINCT source) FROM character_experience_modifiers WHERE kind = %d),
        'world_bosses', (SELECT count(*) FROM gameplay_world_boss_definitions WHERE revision = (SELECT revision FROM
             gameplay_content_publication WHERE family = 'gameplay')),
        'characters', (SELECT count(*) FROM character_base))""" % EVENT_KIND)
    pending = [common.public_change(c) for c in ctx.app.changes if c.get("applies") in ("after_restart", "startup")
               and not c.get("undone") and not c.get("undo_of")]
    problems = {}
    for fam in CHECKS:                     # the same start-up checks each section shows, counted for the overview tiles
        try:
            problems[fam] = len(_problems(ctx, fam) or [])
        except Exception:  # noqa: BLE001 - a missing table: that section says why
            problems[fam] = 0
    return {"counts": counts, "database": rb.db, "live": rb.live, "writable": rb.writable, "pending": pending, "problems": problems,
            "restart": _restart_help(ctx), "server": common.server_status(ctx.app),
            "capabilities": {k: ctx.caps.get(k) for k in ("available", "port", "error")}}


def _restart_help(ctx):
    rb = _rb(ctx)
    port = common.mgmt_port(ctx.app)
    if rb.live:
        return {"where": "the live server (godswar251.service, database godswar)",
                "commands": ["ssh vps", "sudo gw251 backup", "sudo gw251 restart", "gw251 status        # wait for 'ready'",
                             "gw251 logs | grep -iE 'monster-overrides|gm-npc|loot|error' | tail -20"],
                "note": "Everyone online is disconnected for about a minute. Run the start-up check first: a row the "
                        "server rejects keeps it down until the row is fixed or the change is undone."}
    login = (port - 2) if port else "<login-port>"
    return {"where": "the test instance that uses database %s (management port %s)" % (rb.db, port),
            "commands": ["cd ~/gwed/tools-<you>/gwadmin-web/tests",
                         "./make-test-env.sh <n> %s %s stop" % (rb.db, login),
                         "./make-test-env.sh <n> %s %s start     # waits for /readyz" % (rb.db, login)],
            "note": "Shown only: the editor never restarts a game server itself."}


@M.get("preflight")
def preflight(ctx):
    """Every start-up validation of this module, read-only: what would stop the next server start."""
    out = []
    for fam in ("loot", "medusa", "gm_monsters", "gm_npcs", "quests", "events"):
        p = _problems(ctx, fam)
        out.append({"family": fam, "label": FAMILY_TEXT[fam], "ok": not p, "problems": p})
    # GM NPC placements whose model is not on the map are skipped (not fatal), like GmNpcDialoguePolicy
    skipped = _q(ctx, """(SELECT coalesce(json_agg(s.name || ' (map ' || s.map_id || ', ' || s.template_key || ')'), '[]')
        FROM gm_npc_spawns s WHERE s.enabled AND NOT EXISTS (SELECT 1 FROM npc_spawn_definitions d JOIN npc_content_publication p
        ON p.family = 'npcs' AND p.revision = d.revision WHERE d.map_id = s.map_id AND d.template_key = s.template_key))""")
    bad = _q(ctx, """(SELECT coalesce(json_agg(name || ' (object ' || object_id || ')'), '[]') FROM gm_monster_spawns g WHERE
        get_byte(clear_bytes, 0) + 256 * get_byte(clear_bytes, 1) <> octet_length(clear_bytes)
        OR substring(clear_bytes from 9 for 4) <> decode(lpad(to_hex((object_id >> 0) & 255), 2, '0') || lpad(to_hex((object_id >> 8) & 255), 2, '0')
           || lpad(to_hex((object_id >> 16) & 255), 2, '0') || lpad(to_hex((object_id >> 24) & 255), 2, '0'), 'hex')
        OR position(convert_to(template_key, 'UTF8') || decode('00', 'hex') in substring(clear_bytes from 45)) <> 1)""")
    for b_ in bad:
        out[2]["problems"].append("GM spawn %s: its appearance packet does not match the row (the server skips it)" % b_)
        out[2]["ok"] = False
    return {"families": out, "ok": all(f["ok"] for f in out), "warnings": [
        "GM NPC %s: its model is not used on that map, so the server skips it at start-up" % s for s in skipped]}


# =========================================================================== instances (applies at the next entry)
@M.get("instances")
def instances(ctx):
    d = _q(ctx, """json_build_object(
        'legacy', (SELECT coalesce(json_agg(to_jsonb(s) ORDER BY instance_kind), '[]') FROM legacy_instance_settings s),
        'medusa', (SELECT to_jsonb(s) FROM medusa_instance_settings s WHERE instance_key = 'medusa'),
        'rates', (SELECT coalesce(json_agg(json_build_object('key', rate_key, 'value', value) ORDER BY rate_key), '[]') FROM
                  server_rates WHERE rate_key LIKE 'event.%' OR rate_key LIKE '%entr%' OR rate_key LIKE '%wonderland%'
                  OR rate_key LIKE '%medusa%' OR rate_key LIKE '%atlantis%' OR rate_key LIKE '%harbor%'))"""
           if _v(ctx, "(SELECT to_regclass('public.server_rates') IS NOT NULL)") else """json_build_object(
        'legacy', (SELECT coalesce(json_agg(to_jsonb(s) ORDER BY instance_kind), '[]') FROM legacy_instance_settings s),
        'medusa', (SELECT to_jsonb(s) FROM medusa_instance_settings s WHERE instance_key = 'medusa'), 'rates', '[]'::json)""")
    vers = _q(ctx, "json_build_object('1', %s, '2', %s, '3', %s, 'medusa', %s)" % tuple(
        [_ver_expr([("legacy_instance_settings", "instance_kind = %d" % k, "instance_kind")]) for k in (1, 2, 3)] +
        [_ver_expr([("medusa_instance_settings", "instance_key = 'medusa'", "instance_key")])]))
    for r in d["legacy"]:
        r["name"] = INSTANCE_NAMES.get(r["instance_kind"], str(r["instance_kind"]))
        r["version"] = vers.get(str(r["instance_kind"]))
    if d.get("medusa"):
        d["medusa"]["version"] = vers["medusa"]
    return d


@M.post("instances/save")
def instances_save(ctx):
    """POST {which: 'legacy', instance_kind 1-3, free_entry_limit, paid_retry_limit|null, version, advanced: true}
    or {which: 'medusa', daily_entry_limit, version, advanced: true}. Read at the next entry (no restart)."""
    b = ctx.body
    adv = bool(b.get("advanced"))
    if b.get("which") == "medusa":
        n = _int(b.get("daily_entry_limit"), 1, 99, "Medusa entries per day")
        parts = [("medusa_instance_settings", "instance_key = 'medusa'", "instance_key")]
        stmts = [_ver_guard(parts, b.get("version"), "the Medusa entry limit"),
                 "UPDATE medusa_instance_settings SET daily_entry_limit = %d, updated_at = clock_timestamp() WHERE instance_key "
                 "= 'medusa'" % n]
        return _write(ctx, [common.scope(parts[0][0], parts[0][1])], "Medusa Island: %d entries per day" % n, stmts,
                      ["medusa_instance_settings.daily_entry_limit"], applies="now", advanced=adv, target="instances")
    k = _int(b.get("instance_kind"), 1, 3, "instance")
    free = _int(b.get("free_entry_limit"), 0, 99, "free entries per day")
    paid = _int(b.get("paid_retry_limit"), 0, 99, "paid retries", null=True)
    parts = [("legacy_instance_settings", "instance_kind = %d" % k, "instance_kind")]
    stmts = [_ver_guard(parts, b.get("version"), INSTANCE_NAMES[k] + " entries"),
             "UPDATE legacy_instance_settings SET free_entry_limit = %d, paid_retry_limit = %s, updated_at = clock_timestamp() "
             "WHERE instance_kind = %d" % (free, "NULL" if paid is None else paid, k)]
    return _write(ctx, [common.scope(parts[0][0], parts[0][1])], "%s: %d free entries, %s paid retries" % (
        INSTANCE_NAMES[k], free, "unlimited" if paid is None else paid), stmts,
        ["legacy_instance_settings.free_entry_limit", "legacy_instance_settings.paid_retry_limit"], applies="now",
        advanced=adv, target="instances")


# =========================================================================== GM monsters
def _maps(ctx):
    return ctx.catalog.file("maps")


def _map_name(ctx, mid):
    return (_maps(ctx).get(str(mid)) or {}).get("name") or "map %s" % mid


# =========================================================================== GM NPCs + dialogue
def _npc_parts():
    return [("gm_npc_spawns", "true", "id")]


def _dlg_parts(key):
    return _dlg_parts_sql(lit(key))


def _dlg_parts_sql(k):
    return [("gm_npc_dialogues", "dialogue_key = %s" % k, "dialogue_key"),
            ("gm_npc_dialogue_pages", "dialogue_key = %s" % k, "page_index"),
            ("gm_npc_dialogue_buttons", "dialogue_key = %s" % k, "page_index, slot"),
            ("gm_npc_spawns", "dialogue_key = %s" % k, "id")]


@M.get("npc")
def npc(ctx):
    d = _q(ctx, """json_build_object(
        'spawns', (SELECT coalesce(json_agg(to_jsonb(s) ORDER BY s.map_id, s.id), '[]') FROM gm_npc_spawns s),
        'dialogues', (SELECT coalesce(json_agg(to_jsonb(d) || jsonb_build_object('pages', (SELECT coalesce(jsonb_agg(to_jsonb(p) ||
             jsonb_build_object('buttons', (SELECT coalesce(jsonb_agg(to_jsonb(b) ORDER BY b.slot), '[]') FROM gm_npc_dialogue_buttons b
             WHERE b.dialogue_key = p.dialogue_key AND b.page_index = p.page_index)) ORDER BY p.page_index), '[]') FROM
             gm_npc_dialogue_pages p WHERE p.dialogue_key = d.dialogue_key)) ORDER BY d.dialogue_key), '[]') FROM gm_npc_dialogues d),
        'skipped', (SELECT coalesce(json_agg(s.id), '[]') FROM gm_npc_spawns s WHERE NOT EXISTS (SELECT 1 FROM npc_spawn_definitions d
             JOIN npc_content_publication p ON p.family = 'npcs' AND p.revision = d.revision WHERE d.map_id = s.map_id AND
             d.template_key = s.template_key)))""")
    d["spawns_version"] = _version(ctx, _npc_parts())
    vers = _q(ctx, "(SELECT coalesce(json_object_agg(dd.dialogue_key, %s), '{}') FROM gm_npc_dialogues dd)" % _ver_expr(
        _dlg_parts_sql("dd.dialogue_key")[:3]))
    for x in d["dialogues"]:
        x["version"] = vers.get(x["dialogue_key"])
    for s in d["spawns"]:
        s["map_name"] = _map_name(ctx, s["map_id"])
    d["problems"] = _problems(ctx, "gm_npcs")
    d["default_function_flag"] = DEFAULT_FUNCTION_FLAG
    return d


@M.get(r"npc/templates/(\d+)")
def npc_templates(ctx, mid):
    """the NPC models published on a map: a GM NPC can only use one of these (GmNpcDialoguePolicy.BuildPlacements)."""
    mid = _int(mid, 0, 255, "map")
    rows = _q(ctx, """(SELECT coalesce(json_agg(r ORDER BY r.template_key), '[]') FROM (SELECT d.template_key, min(d.npc_key) AS npc_key,
        min(d.appearance_type) AS appearance_type, count(*) AS used, min(d.pos_x) AS x, min(d.pos_z) AS z FROM npc_spawn_definitions d
        JOIN npc_content_publication p ON p.family = 'npcs' AND p.revision = d.revision WHERE d.map_id = %d GROUP BY d.template_key) r)""" % mid)
    npcs = ctx.catalog.file("npcs")
    for r in rows:
        n = npcs.get(r["npc_key"]) or {}
        t = (n.get("templates") or {}).get(r["template_key"]) or {}
        r["name"] = t.get("name") or n.get("name") or r["template_key"]
        r["desc"] = n.get("desc") or ""
    return rows


@M.post("npc/spawn/save")
def npc_spawn_save(ctx):
    """POST {id|null, version (of all GM NPC placements), name, map_id, template_key, npc_key, dialogue_key|null, x, z, facing,
    appearance_type|null (copy the model's), enabled, note}."""
    b = ctx.body
    sid = _int(b.get("id"), 1, 2 ** 62, "GM NPC", null=True)
    mid = _int(b.get("map_id"), 0, 255, "map")
    tk = _text(b.get("template_key"), "NPC model", 255, rx=r"^[A-Za-z0-9_\-]+$")
    pub = _q(ctx, "(SELECT to_jsonb(x) FROM (SELECT min(d.appearance_type) AS appearance_type FROM npc_spawn_definitions d JOIN "
                  "npc_content_publication p ON p.family = 'npcs' AND p.revision = d.revision WHERE d.map_id = %d AND d.template_key = %s "
                  "HAVING count(*) > 0) x)" % (mid, lit(tk)))
    if not pub:
        raise Bad("the model %s is not used by any NPC on %s. The server only places a GM NPC with a model already on that map "
                  "(the client would load nothing); pick one from the list." % (tk, _map_name(ctx, mid)))
    name = _text(b.get("name"), "name", 120, rx=r"^[\x20-\x7e]+$")
    key = _text(b.get("npc_key") or "GM_" + re.sub(r"[^A-Za-z0-9_]", "_", name)[:60], "NPC key", 96, rx=r"^[A-Za-z0-9_\-]+$")
    dk = b.get("dialogue_key") or None
    if dk is not None:
        dk = _text(dk, "dialogue", 120)
        if not _v(ctx, "(SELECT EXISTS (SELECT 1 FROM gm_npc_dialogues WHERE dialogue_key = %s))" % lit(dk)):
            raise Bad("no GM dialogue %s (make it on the Dialogues tab first)" % dk)
    other = "id <> %d" % sid if sid else "true"
    if _v(ctx, "(SELECT EXISTS (SELECT 1 FROM gm_npc_spawns WHERE npc_key = %s AND map_id = %d AND %s))" % (lit(key), mid, other)):
        raise Bad("another GM NPC on this map already uses the key %s (a key may be used once per map)" % key)
    if _v(ctx, "(SELECT EXISTS (SELECT 1 FROM gm_npc_spawns WHERE name = %s AND %s))" % (lit(name), other)):
        raise Bad("the name %s is used by another GM NPC" % name)
    vals = {"name": name, "map_id": mid, "npc_key": key, "template_key": tk, "dialogue_key": dk,
            "appearance_type": _int(b.get("appearance_type") if b.get("appearance_type") not in (None, "") else pub["appearance_type"],
                                    0, 4294967295, "appearance type"),
            "pos_x": round(_float(b.get("x"), "X"), 2), "pos_z": round(_float(b.get("z"), "Z"), 2),
            "facing": _float(b.get("facing", 0) or 0, "facing", -1000, 1000), "enabled": _bool(b.get("enabled", True)),
            "note": _text(b.get("note", ""), "note", 2000, empty=True)}
    stmts = [_ver_guard(_npc_parts(), b.get("version"), "the GM NPC list")]
    if sid:
        cur = _q(ctx, "(SELECT to_jsonb(x) FROM (SELECT map_id, object_id FROM gm_npc_spawns WHERE id = %d) x)" % sid)
        if not cur:
            raise NotFound("no GM NPC #%d" % sid)
        if int(cur["map_id"]) != mid:
            vals["object_id"] = _free_objects(ctx, mid, 1)[0]
        stmts.append("UPDATE gm_npc_spawns SET %s, updated_at = now(), updated_by = 'gwadmin-web' WHERE id = %d" % (
            ", ".join("%s = %s" % (ident(c), lit(v)) for c, v in vals.items()), sid))
        sc = [common.scope("gm_npc_spawns", "id = %d" % sid)]
        act = "GM NPC %s on %s at %.0f, %.0f" % (name, _map_name(ctx, mid), vals["pos_x"], vals["pos_z"])
    else:
        if _v(ctx, "(SELECT count(*) FROM gm_npc_spawns)") >= GM_NPC_MAX:
            raise Bad("the server takes at most %d GM NPCs" % GM_NPC_MAX)
        vals["object_id"] = _free_objects(ctx, mid, 1)[0]
        vals["updated_by"] = "gwadmin-web"
        stmts.append(common.insert_sql("gm_npc_spawns", vals))
        sc = [common.scope("gm_npc_spawns", "npc_key = %s" % lit(key))]
        act = "add GM NPC %s (%s) on %s at %.0f, %.0f" % (name, tk, _map_name(ctx, mid), vals["pos_x"], vals["pos_z"])
    return _write(ctx, sc, act, stmts, ["gm_npc_spawns.*"], guard=["gm_npcs"], target="gm npcs")


@M.post("npc/spawn/delete")
def npc_spawn_delete(ctx):
    b = ctx.body
    sid = _int(b.get("id"), 1, 2 ** 62, "GM NPC")
    nm = _v(ctx, "(SELECT name FROM gm_npc_spawns WHERE id = %d)" % sid)
    if not nm:
        raise NotFound("no GM NPC #%d" % sid)
    stmts = [_ver_guard(_npc_parts(), b.get("version"), "the GM NPC list"), "DELETE FROM gm_npc_spawns WHERE id = %d" % sid]
    return _write(ctx, [common.scope("gm_npc_spawns", "id = %d" % sid)], "delete GM NPC %s" % nm, stmts, ["gm_npc_spawns.*"],
                  guard=["gm_npcs"], target="gm npcs")


@M.post("npc/dialogue/save")
def dialogue_save(ctx):
    """POST {dialogue_key, version, display_name, function_flag, entry_page, enabled, note, pages: [{page_index, body_text, note,
    buttons: [{slot 1-12, label, result_number, next_page_index|null}]}]} - the whole tree in one transaction."""
    b = ctx.body
    key = _text(b.get("dialogue_key"), "dialogue key", 120, rx=r"^[A-Za-z0-9_\-.]+$")
    pages = list(b.get("pages") or [])
    if not pages:
        raise Bad("a dialogue needs at least one page")
    if len(pages) > 200:
        raise Bad("at most 200 pages")
    pidx, prow, brow, results = set(), [], [], set()
    for p in pages:
        pi = _int(p.get("page_index"), 1, 100000, "page number")
        if pi in pidx:
            raise Bad("two pages have number %d" % pi)
        pidx.add(pi)
        prow.append({"dialogue_key": key, "page_index": pi, "body_text": _text(p.get("body_text", ""), "page %d text" % pi, 4000, empty=True),
                     "note": _text(p.get("note", ""), "page note", 2000, empty=True)})
        slots = set()
        for x in p.get("buttons") or []:
            sl = _int(x.get("slot"), 1, 12, "page %d button slot" % pi)
            if sl in slots:
                raise Bad("page %d has two buttons in slot %d" % (pi, sl))
            slots.add(sl)
            # the number the client sends back is the wire id page * 1000 + slot (GmNpcDialoguePolicy.ButtonSubId), and
            # the server looks the click up by result_number: so result_number IS that wire id (upstream's GM tool
            # writes the same), never a free number - a different one makes the button do nothing in game
            rn = pi * 1000 + sl
            if rn in results:
                raise Bad("page %d button %d is twice in this dialogue" % (pi, sl))
            results.add(rn)
            brow.append({"dialogue_key": key, "page_index": pi, "slot": sl, "label": _text(x.get("label", ""), "button label", 120, empty=True),
                         "result_number": rn, "next_page_index": _int(x.get("next_page_index"), 1, 100000, "next page", null=True)})
    for x in brow:
        if x["next_page_index"] is not None and x["next_page_index"] not in pidx:
            raise Bad("page %d button %d leads to page %d, which does not exist" % (x["page_index"], x["slot"], x["next_page_index"]))
    ep = _int(b.get("entry_page", min(pidx)), 1, 100000, "first page")
    if ep not in pidx:
        raise Bad("the first page %d does not exist" % ep)
    d = {"dialogue_key": key, "display_name": _text(b.get("display_name", ""), "title", 255, empty=True),
         "function_flag": _int(b.get("function_flag", DEFAULT_FUNCTION_FLAG), 0, 67108864, "client function slot"),
         "entry_page": ep, "enabled": _bool(b.get("enabled", True)), "note": _text(b.get("note", ""), "note", 2000, empty=True),
         "updated_by": "gwadmin-web"}
    parts = _dlg_parts(key)
    stmts = [_ver_guard(parts[:3], b.get("version"), "the dialogue " + key),
             _upsert("gm_npc_dialogues", ["dialogue_key"], d),
             "DELETE FROM gm_npc_dialogue_buttons WHERE dialogue_key = %s" % lit(key),
             "DELETE FROM gm_npc_dialogue_pages WHERE dialogue_key = %s AND page_index NOT IN (%s)" % (lit(key), ", ".join(str(x) for x in sorted(pidx)))]
    stmts += ["%s ON CONFLICT (dialogue_key, page_index) DO UPDATE SET body_text = EXCLUDED.body_text, note = EXCLUDED.note" %
              common.insert_sql("gm_npc_dialogue_pages", p) for p in prow]
    stmts += [common.insert_sql("gm_npc_dialogue_buttons", x) for x in brow]
    return _write(ctx, [common.scope(t_, w_) for t_, w_, _ in parts[:3]], "GM dialogue %s: %d pages, %d buttons" % (key, len(prow), len(brow)),
                  stmts, ["gm_npc_dialogues.*", "gm_npc_dialogue_pages.*", "gm_npc_dialogue_buttons.*"], guard=["gm_npcs"],
                  target="gm dialogue " + key)


@M.post("npc/dialogue/delete")
def dialogue_delete(ctx):
    """the tree, its pages and buttons; GM NPCs that used it keep standing but cannot be clicked (dialogue_key -> NULL)."""
    b = ctx.body
    key = _text(b.get("dialogue_key"), "dialogue key", 120)
    parts = _dlg_parts(key)
    stmts = [_ver_guard(parts[:3], b.get("version"), "the dialogue " + key),
             "DELETE FROM gm_npc_dialogues WHERE dialogue_key = %s" % lit(key)]
    users = _q(ctx, "(SELECT coalesce(json_agg(id), '[]') FROM gm_npc_spawns WHERE dialogue_key = %s)" % lit(key))
    sc = [common.scope(t_, w_) for t_, w_, _ in parts[:3]]
    if users:      # keyed by id: after the delete these rows no longer match dialogue_key = K
        sc.append(common.scope("gm_npc_spawns", "id IN (%s)" % ", ".join(str(int(i)) for i in users)))
    return _write(ctx, sc, "delete GM dialogue %s" % key, stmts,
                  ["gm_npc_dialogues.*", "gm_npc_dialogue_pages.*", "gm_npc_dialogue_buttons.*", "gm_npc_spawns.dialogue_key"],
                  guard=["gm_npcs"], target="gm dialogue " + key)


# =========================================================================== targets (events and gifts)
def _targets(ctx, t):
    """characters of a group: {all | camp 0/1 | class 0-3 | minlv..maxlv | ids: [..]} -> rows with online state."""
    t = t or {}
    where = ["c.lifecycle_state = 'active'"]
    if t.get("camp") not in (None, "", "all"):
        where.append("c.camp = %d" % _int(t.get("camp"), 0, 1, "camp"))
    if t.get("class") not in (None, "", "all"):
        where.append("c.profession = %d" % _int(t.get("class"), 0, 3, "class"))
    if t.get("minlv") not in (None, ""):
        where.append("c.fighter_job_lv >= %d" % _int(t.get("minlv"), 1, 200, "lowest level"))
    if t.get("maxlv") not in (None, ""):
        where.append("c.fighter_job_lv <= %d" % _int(t.get("maxlv"), 1, 200, "highest level"))
    if t.get("ids"):
        ids = [_int(x, 1, INT_MAX, "character") for x in t["ids"]][:5000]
        where.append("c.id IN (%s)" % ", ".join(str(x) for x in ids))
    rows = _q(ctx, """(SELECT coalesce(json_agg(r ORDER BY r.id), '[]') FROM (SELECT c.id, c.name, c.fighter_job_lv AS level, c.camp,
        c.profession, c."Money" AS silver, c."Stone" AS gold, c."BindingGold" AS bgold,
        (c.checkpoint_owner_id IS NOT NULL OR a.login_presence_token IS NOT NULL OR a.login_status <> 0) AS online
        FROM character_base c JOIN accounts a ON a.id = c.account_id WHERE %s) r)""" % " AND ".join(where))
    return rows


@M.post("targets")
def targets(ctx):
    rows = _targets(ctx, ctx.body)
    return {"characters": rows, "online": sum(1 for r in rows if r["online"]), "offline": sum(1 for r in rows if not r["online"])}


# =========================================================================== EXP events
@M.get("events")
def events(ctx):
    d = _q(ctx, """json_build_object(
        'events', (SELECT coalesce(json_agg(e ORDER BY e.activated_at DESC), '[]') FROM (SELECT source, min(status_id) AS status_id,
             min(bonus_basis_points) AS bonus_basis_points, min(activated_at) AS activated_at, max(expires_at) AS expires_at,
             count(*) AS characters, sum(CASE WHEN remaining_online_ticks > 0 OR remaining_online_ticks IS NULL THEN 1 ELSE 0 END)
             AS active FROM character_experience_modifiers WHERE kind = %(k)d GROUP BY source) e),
        'boosts', (SELECT coalesce(json_agg(b ORDER BY b.kind), '[]') FROM (SELECT kind, status_id, count(*) AS characters FROM
             character_experience_modifiers GROUP BY kind, status_id) b),
        'reward_settings', (SELECT to_jsonb(s) FROM monster_reward_settings s WHERE setting_id = 1),
        'now', now())""" % {"k": EVENT_KIND})
    if _v(ctx, "(SELECT to_regclass('public.server_rates') IS NOT NULL)"):
        d["rates"] = _q(ctx, "(SELECT coalesce(json_agg(json_build_object('key', rate_key, 'value', value) ORDER BY rate_key), '[]') "
                             "FROM server_rates WHERE rate_key LIKE 'exp.%')")
    else:
        d["rates"] = []
    d["statuses"] = EVENT_STATUSES
    d["kind"] = EVENT_KIND
    d["templates"] = [
        {"name": "Double EXP weekend", "status_id": 511, "bonus_pct": 100, "hours": 48, "start": "next_saturday"},
        {"name": "Triple EXP evening", "status_id": 586, "bonus_pct": 200, "hours": 4, "start": "today_18"},
        {"name": "Holiday EXP week", "status_id": 1007, "bonus_pct": 50, "hours": 168, "start": "now"},
        {"name": "Newcomer boost (level 1-40)", "status_id": 508, "bonus_pct": 100, "hours": 72, "start": "now", "maxlv": 40},
    ]
    return d


def _ts(v, what):
    try:
        t = datetime.datetime.fromisoformat(str(v).replace("Z", "+00:00"))
    except ValueError:
        raise Bad("%s must be a date and time (got %r)" % (what, v))
    if t.tzinfo is None:
        raise Bad("%s needs a time zone" % what)
    return t.astimezone(datetime.timezone.utc)


@M.post("events/exp/start")
def exp_start(ctx):
    """POST {name, status_id, bonus_pct (1-100000 %), start, end (ISO with zone), target {...}, advanced: true} - one EXP boost
    row per OFFLINE character of the group (kind 200, source 'gm-event:<name>'); online characters are skipped (listed)."""
    b = ctx.body
    name = _text(b.get("name"), "event name", 64 - len(EVENT_PREFIX), rx=r"^[A-Za-z0-9 _\-.!']+$")
    src = EVENT_PREFIX + name
    status = _int(b.get("status_id"), 1, 65535, "buff icon")
    if status not in EVENT_STATUSES:
        raise Bad("pick one of the EXP buff icons the client knows: %s" % ", ".join(str(x) for x in EVENT_STATUSES))
    bonus = _int(round(float(b.get("bonus_pct") or 0) * 100), 1, 10_000_000, "bonus (0.01 % - 100,000 %)")
    st, en = _ts(b.get("start"), "start"), _ts(b.get("end"), "end")
    if en <= st:
        raise Bad("the end must be after the start")
    if (en - st).days > 366:
        raise Bad("an event lasts at most a year")
    rows = _targets(ctx, b.get("target"))
    off = [r for r in rows if not r["online"]]
    on = [r for r in rows if r["online"]]
    if not off:
        raise Bad("no offline character in this group (%d online: they get it when you apply the event again after they "
                  "log out)" % len(on) if on else "no character matches this group")
    ids = ", ".join(str(r["id"]) for r in off)
    stmts = ["""INSERT INTO character_experience_modifiers (character_id, status_id, kind, bonus_basis_points, priority, source,
        activated_at, expires_at, remaining_online_ticks) SELECT c.id, %(s)d, %(k)d, %(b)d, 1, %(src)s, %(st)s::timestamptz,
        %(en)s::timestamptz, NULL FROM character_base c WHERE c.id IN (%(ids)s)
        ON CONFLICT (character_id, kind) DO UPDATE SET status_id = EXCLUDED.status_id, bonus_basis_points = EXCLUDED.bonus_basis_points,
        priority = EXCLUDED.priority, source = EXCLUDED.source, activated_at = EXCLUDED.activated_at, expires_at = EXCLUDED.expires_at,
        remaining_online_ticks = NULL""" % {"s": status, "k": EVENT_KIND, "b": bonus, "src": lit(src), "st": lit(st.isoformat()),
                                            "en": lit(en.isoformat()), "ids": ids}]
    r = _write(ctx, [common.scope("character_experience_modifiers", "kind = %d AND character_id IN (%s)" % (EVENT_KIND, ids))],
               "EXP event %s: +%s %% for %d characters (%s - %s UTC)" % (name, bonus / 100, len(off), st.strftime("%Y-%m-%d %H:%M"),
                                                                          en.strftime("%Y-%m-%d %H:%M")),
               stmts, ["character_experience_modifiers.*"], guard=["events"], applies="next_login", target="exp event " + name,
               advanced=bool(b.get("advanced")), lock_cids=[r_["id"] for r_ in off])
    r["applied"] = [{"id": x["id"], "name": x["name"]} for x in off]
    r["skipped"] = [{"id": x["id"], "name": x["name"], "why": "online"} for x in on]
    return r


@M.post("events/exp/stop")
def exp_stop(ctx):
    """POST {name, advanced: true} - remove the event's rows of every OFFLINE character (online ones are listed)."""
    b = ctx.body
    name = _text(b.get("name"), "event name", 64)
    src = name if name.startswith(EVENT_PREFIX) else EVENT_PREFIX + name
    who = _q(ctx, """(SELECT coalesce(json_agg(json_build_object('id', c.id, 'name', c.name, 'online', c.checkpoint_owner_id IS NOT NULL
        OR a.login_presence_token IS NOT NULL OR a.login_status <> 0) ORDER BY c.id), '[]') FROM character_experience_modifiers m
        JOIN character_base c ON c.id = m.character_id JOIN accounts a ON a.id = c.account_id WHERE m.kind = %d AND m.source = %s)"""
             % (EVENT_KIND, lit(src)))
    off = [x for x in who if not x["online"]]
    if not off:
        raise Bad("no offline character has the event %s%s" % (src[len(EVENT_PREFIX):], (" (%d online)" % len(who)) if who else ""))
    ids = ", ".join(str(x["id"]) for x in off)
    r = _write(ctx, [common.scope("character_experience_modifiers", "kind = %d AND character_id IN (%s)" % (EVENT_KIND, ids))],
               "end EXP event %s for %d characters" % (src[len(EVENT_PREFIX):], len(off)),
               ["DELETE FROM character_experience_modifiers WHERE kind = %d AND source = %s AND character_id IN (%s)" % (EVENT_KIND, lit(src), ids)],
               ["character_experience_modifiers.*"], guard=["events"], applies="next_login", target="exp event",
               advanced=bool(b.get("advanced")), lock_cids=[x["id"] for x in off])
    r["applied"] = off
    r["skipped"] = [dict(x, why="online") for x in who if x["online"]]
    return r


# =========================================================================== event gifts (live for online characters)
@M.post("events/gift")
def gift(ctx):
    """POST {what: 'item'|'money', item_id, quantity, item_quality, item_grade, bound, silver, gold, bgold, target {...}} -
    per character through the shared save path: online + round-2 -> the running server applies it (the player sees it at
    once); offline -> guarded database write (next login); online on a stock server -> skipped with the reason."""
    b = ctx.body
    rows = _targets(ctx, b.get("target"))
    if not rows:
        raise Bad("no character matches this group")
    if len(rows) > 500:
        raise Bad("at most 500 characters per gift (%d match)" % len(rows))
    _need_writable(ctx)
    out = []
    if b.get("what") == "item":
        pid, meta = _item(ctx, b.get("item_id"))
        p = {"item": pid, "quantity": _int(b.get("quantity", 1), 1, 9999, "quantity")}
        for k, (lo, hi, src) in {"quality": (0, 20, "item_quality"), "grade": (0, 25, "item_grade"), "bound": (0, 1, "bound")}.items():
            if b.get(src) not in (None, ""):
                p[k] = _int(b.get(src), lo, hi, k)
        for c in rows:
            out.append(_one_gift(ctx, c, lambda c=c: ctx.bag_item(c["id"], "add", p)))
        what = "%s x%d" % (meta["name"], p["quantity"])
    elif b.get("what") == "money":
        add = {"Money": _int(b.get("silver", 0) or 0, 0, INT_MAX, "Silver"), "Stone": _int(b.get("gold", 0) or 0, 0, INT_MAX, "Gold"),
               "BindingGold": _int(b.get("bgold", 0) or 0, 0, INT_MAX, "B-Gold")}
        add = {k: v for k, v in add.items() if v}
        if not add:
            raise Bad("give some Silver, Gold or B-Gold")
        cur_key = {"Money": "silver", "Stone": "gold", "BindingGold": "bgold"}
        for c in rows:
            vals = {k: min(INT_MAX, int(c[cur_key[k]]) + v) for k, v in add.items()}
            exp = {k: c[cur_key[k]] for k in add}
            out.append(_one_gift(ctx, c, lambda c=c, vals=vals, exp=exp: ctx.set_character_fields(
                c["id"], vals, expected=exp, label="event gift " + ", ".join("%s +%s" % (
                    {"Money": "Silver", "Stone": "Gold", "BindingGold": "B-Gold"}[k], "{:,}".format(v)) for k, v in add.items()))))
        what = ", ".join("%s +%s" % ({"Money": "Silver", "Stone": "Gold", "BindingGold": "B-Gold"}[k], "{:,}".format(v)) for k, v in add.items())
    else:
        raise Bad("what must be 'item' or 'money'")
    return {"gift": what, "results": out, "live": sum(1 for x in out if x.get("mode") == "live"),
            "database": sum(1 for x in out if x.get("mode") == "database"), "skipped": sum(1 for x in out if not x.get("ok"))}


def _one_gift(ctx, c, fn):
    try:
        r = fn()
        return {"id": c["id"], "name": c["name"], "ok": True, "mode": r.get("mode"), "applies_text": r.get("applies_text"),
                "change": (r.get("change") or {}).get("id")}
    except common.OnlineRefused as e:
        return {"id": c["id"], "name": c["name"], "ok": False, "why": str(e), "online": True}
    except (Bad, Refused, common.Conflict, common.RebornError) as e:
        return {"id": c["id"], "name": c["name"], "ok": False, "why": str(e)}


# =========================================================================== read-only views
@M.get("bosses")
def bosses(ctx):
    d = _q(ctx, """json_build_object(
        'bosses', (SELECT coalesce(json_agg(to_jsonb(b) ORDER BY b.map_id), '[]') FROM gameplay_world_boss_definitions b WHERE
             b.revision = (SELECT revision FROM gameplay_content_publication WHERE family = 'gameplay')),
        'control', (SELECT coalesce(json_agg(to_jsonb(c) - 'death_token' ORDER BY c.map_id), '[]') FROM faction_area_experience_control c),
        'pending', (SELECT coalesce(json_agg(to_jsonb(p)), '[]') FROM gameplay_pending_world_boss_areas p WHERE p.revision =
             (SELECT revision FROM gameplay_content_publication WHERE family = 'gameplay')),
        'revision', (SELECT revision FROM gameplay_content_publication WHERE family = 'gameplay'), 'now', now(),
        'respawn_minutes', (SELECT coalesce(json_object_agg(substring(rate_key from 'map_([0-9]+)$'), value), '{}')
             FROM server_rates WHERE rate_key ~ '^world_boss\\.respawn_minutes_map_[0-9]+$' AND value <> 0))""")
    for x in d["bosses"] + d["control"] + d["pending"]:
        if "map_id" in x:
            x["map_name"] = _map_name(ctx, x["map_id"])
    d["why"] = ("The world bosses come with the game data. Change their stats with their map on Monster stats & curve; if "
                 "stronger world-boss attacks are switched on under Server rates, that setting still applies (except for the "
                 "bosses noted on their row). Their drops are under Loot & drops.")
    # mr4 (25 Nov rebuild): Mardonius's Thermopylae is built in code (not listed on Monster stats & curve); the four bosses
    # added as GM spawns have their attack set per spawn. Neither is covered by the W25 stronger-attack switch.
    rebuilt = {3, 15, 18, 19}
    for b in d["bosses"]:
        m = int(b.get("map_id") or -1)
        if m == 8:
            b["note"] = ("Its map is built into the server, so it is not listed on Monster stats & curve. Its attack is set by its "
                         "25 Nov rebuild; the stronger world-boss attack switch does not change it.")
        elif m in rebuilt:
            b["note"] = ("Its attack is set on its own spawn (GM monsters), not on Monster stats & curve. These bosses' attack is set "
                         "by their 25 Nov rebuild; the stronger world-boss attack switch does not change them.")
        minutes = (d.get("respawn_minutes") or {}).get(str(m))
        if minutes:
            b["respawn_setting_minutes"] = float(minutes)
    return d


# IG3 (the admin 25 Nov: "options to refresh/respawn a world boss. Add gui in server editor too"): the running game server's
# own view of every world boss (GET /admin/world-bosses) and the two GM controls behind the page's buttons. The server
# does the work, refuses a boss that is fighting unless forced, and writes the operator log.
@M.get("bosses/live")
def bosses_live(ctx):
    port = common.mgmt_port(ctx.app)
    if not port:
        return {"connected": False, "why": "Game server not connected: live times need the running server."}
    try:
        st, doc = common._http("GET", port, "/admin/world-bosses", timeout=6.0)
    except Exception as e:  # noqa: BLE001
        return {"connected": False, "why": "The game server did not answer (%s)." % e}
    if st == 404:
        return {"connected": False, "why": "This game server has no live boss timers yet (it needs the IG3 server release)."}
    if st != 200 or not isinstance(doc, dict):
        return {"connected": False, "why": "The game server answered HTTP %s." % st}
    doc["connected"] = True
    return doc


@M.post("bosses/control")
def bosses_control(ctx):
    b = ctx.body or {}
    action = b.get("action")
    if action not in ("respawn", "reset"):
        raise Bad("action must be respawn or reset")
    common.stage_refuse_action("Respawning or re-timing a world boss happens")
    port = common.mgmt_port(ctx.app)
    if not port:
        raise Bad("Game server not connected.")
    body = {"actor": ("web:" + (getattr(common.ACTOR, "name", None) or "editor"))[:64],   # the server keeps one "web:"
            "map": common.to_int(b.get("map"), 0, 32767, "map")}
    if action == "respawn":
        body["force"] = bool(b.get("force"))
    path = "/admin/world-boss/respawn" if action == "respawn" else "/admin/world-boss/reset-timer"
    st, doc = common._http("POST", port, path, body, timeout=10.0)
    if st == 409:
        raise common.Conflict((doc or {}).get("error") if isinstance(doc, dict) else str(doc))
    if st != 200 or not isinstance(doc, dict) or not doc.get("ok"):
        raise Bad("the game server did not do it (HTTP %s: %s)" % (st, (doc or {}).get("error") if isinstance(doc, dict) else doc))
    return doc


@M.get("calendar")
def calendar(ctx):
    d = _q(ctx, """json_build_object(
        'realms', (SELECT coalesce(json_agg(json_build_object('id', s.id, 'name', s.name, 'enabled', s.enabled, 'host', s.ip_address,
             'game_port', s.game_port, 'time_zone', s.time_zone_id, 'time_zone_revision', s.time_zone_revision,
             'time_zone_updated_at', s.time_zone_updated_at, 'time_zone_updated_by', s.time_zone_updated_by,
             'local_now', to_char(now() AT TIME ZONE s.time_zone_id, 'YYYY-MM-DD HH24:MI:SS'),
             'local_dow', to_char(now() AT TIME ZONE s.time_zone_id, 'FMDay'),
             'utc_offset', to_char(now() AT TIME ZONE s.time_zone_id - now() AT TIME ZONE 'UTC', 'HH24:MI'),
             'next_reset_utc', ((date_trunc('day', now() AT TIME ZONE s.time_zone_id) + interval '1 day') AT TIME ZONE s.time_zone_id))
             ORDER BY s.id), '[]') FROM server s),
        'audit', (SELECT coalesce(json_agg(to_jsonb(a) ORDER BY 1 DESC), '[]') FROM (SELECT * FROM server_time_zone_audit ORDER BY 1 DESC LIMIT 20) a),
        'now_utc', now())""")
    d["why"] = "The game reads the calendar when it starts, so a saved change takes effect after the next server restart."
    d["writable"] = bool(ctx.rb and ctx.rb.writable)
    d["zones"] = _q(ctx, "(SELECT json_agg(name ORDER BY name) FROM pg_timezone_names WHERE name LIKE '%/%' AND name NOT LIKE 'posix/%' AND name NOT LIKE 'right/%')")
    return d


def _calendar_zone(value):
    if not isinstance(value, str) or len(value) > 64 or not re.fullmatch(r"[A-Za-z0-9_+-]+(?:/[A-Za-z0-9_+-]+)+", value):
        raise Bad("Choose an IANA time zone, for example Australia/Brisbane")
    try:
        ZoneInfo(value)
    except (ZoneInfoNotFoundError, ValueError):
        raise Bad("Unknown time zone: %s" % value)
    return value


@M.post("calendar")
def save_calendar(ctx):
    _need_writable(ctx)
    b = ctx.body
    rid = _int(b.get("realm"), 1, INT_MAX, "realm")
    revision = _int(b.get("expected_revision"), 1, 9_007_199_254_740_991, "calendar revision")
    zone = _calendar_zone(b.get("time_zone"))
    if not _v(ctx, "EXISTS (SELECT 1 FROM pg_timezone_names WHERE name = %s)" % lit(zone)):
        raise Bad("The database does not recognize that time zone")
    current = next((r for r in calendar(ctx)["realms"] if r["id"] == rid), None)
    if not current:
        raise NotFound("No realm #%d" % rid)
    if current["time_zone_revision"] != revision:
        raise common.Conflict("The realm calendar changed. Reload before saving.")
    if current["time_zone"] == zone:
        return {"unchanged": True, "applies": "after_restart", "calendar": calendar(ctx)}
    sql = "UPDATE server SET time_zone_id = %s, time_zone_revision = time_zone_revision + 1, time_zone_updated_at = clock_timestamp(), time_zone_updated_by = 'web:calendar' WHERE id = %d" % (lit(zone), rid)
    result = ctx.rows_write([common.scope("server", "id = %d" % rid, pk=["id"], counters=["time_zone_revision"], ignore=["time_zone_updated_at", "time_zone_updated_by"])],
        "realm #%d calendar: %s to %s" % (rid, current["time_zone"], zone), lambda before: [sql],
        fields=["server.time_zone_id"], advanced=True, applies="after_restart", target="realm #%d" % rid,
        expected=[{"table": "server", "where": {"id": rid}, "values": {"time_zone_revision": revision}}],
        no_undo="Calendar audit is append-only. To revert, select the previous time zone and save a new revision, then coordinate a game restart.")
    result["calendar"] = calendar(ctx)
    return result


@M.get("balances")
def balances(ctx):
    return _q(ctx, """json_build_object(
        'crier', json_build_object('revision', (SELECT revision FROM faction_crier_balance_settings WHERE setting_id = 1),
             'meta', (SELECT to_jsonb(r) FROM faction_crier_balance_revisions r WHERE r.revision = (SELECT revision FROM faction_crier_balance_settings WHERE setting_id = 1)),
             'tiers', (SELECT coalesce(json_agg(to_jsonb(t) ORDER BY t.minimum_level), '[]') FROM faction_crier_balance_tiers t WHERE
                  t.balance_revision = (SELECT revision FROM faction_crier_balance_settings WHERE setting_id = 1)),
             'options', (SELECT coalesce(json_agg(to_jsonb(o) ORDER BY o.sub_id), '[]') FROM faction_crier_balance_options o WHERE
                  o.balance_revision = (SELECT revision FROM faction_crier_balance_settings WHERE setting_id = 1))),
        'award', json_build_object('publication', (SELECT to_jsonb(p) FROM online_award_balance_publication p WHERE family = 'online-award'),
             'entries', (SELECT coalesce(json_agg(to_jsonb(e) ORDER BY e.reward_order), '[]') FROM online_award_balance_entries e WHERE
                  e.revision = (SELECT revision FROM online_award_balance_publication WHERE family = 'online-award'))),
        'why', 'These amounts come with the game data and are checked when the server starts, so the editor shows them '
               'without changing them. The Online Award items are edited on the Online award page.')""")


@M.get("shops")
def shops(ctx):
    s = ctx.catalog.file("shops")
    cats = []
    for name, c in sorted((s.get("server_catalogues") or {}).items()):
        cats.append({"name": name, "label": re.sub(r"(?<=[a-z])(?=[A-Z])", " ", name), "currency": c.get("currency"),
                     "entries": c.get("entries") or []})
    return {"catalogues": cats, "client_items": len((s.get("client_shop_list") or {}).get("items") or []),
            "why": s.get("why_read_only") or "compiled into the server", "currencies": ctx.catalog.file("currencies")}


# ---- game service controls (start / stop / restart / backup / logs): one fixed root helper behind a unix socket
# (Development/server-control/control.py). The editor decides who may call it (an editor_admin sign-in, enforced for every
# request by editor_auth) and how: a stop or restart with players online needs the count the person saw AND an explicit
# acknowledgement, re-checked here against the database at POST time. Env names exist so the tests can use a stub helper.
CONTROL_SOCK = os.environ.get("GWED_CONTROL_SOCKET", "/run/gweditor-control.sock")
CONTROL_ROOT = os.environ.get("GWED_CONTROL_ROOT", "/run/gweditor-control")
CONTROL_TEST = os.environ.get("GWED_CONTROL_TEST") == "1"        # tests only: lets a non-live rig talk to a STUB helper
CONTROL_LOCK = threading.Lock()
CONTROL_ACTIONS = ("start", "stop", "restart", "backup", "logs")
DISRUPTIVE = ("stop", "restart")
_SECRETS = [(re.compile(r"(?i)\bbearer\s+[A-Za-z0-9._~+/=-]+"), "Bearer [hidden]"),
            (re.compile(r"(?i)(password|passwd|pwd|secret|token|api[_-]?key|apikey|authorization|bearer|connectionstring)([\"']?\s*[=:]\s*|\s+)(\"[^\"]*\"|'[^']*'|[^\s;,&]+)"), r"\1\2[hidden]"),
            (re.compile(r"(?i)\b(postgres(?:ql)?|mysql|mariadb|redis|amqp|https?)://([^/\s:@]+):([^@\s]+)@"), r"\1://\2:[hidden]@"),
            (re.compile(r"\b[A-Fa-f0-9]{32,}\b"), "[hidden]"), (re.compile(r"\b[A-Za-z0-9_\-]{40,}\b"), "[hidden]")]


def redact(text):
    """No secrets in anything the page shows (the helper redacts as well; this is the second layer)."""
    for rx, sub in _SECRETS:
        text = rx.sub(sub, text)
    return text


def _control_ok(ctx):
    rb = ctx.rb
    allowed = bool(rb and ((rb.live and rb.db == "godswar") or CONTROL_TEST))
    return allowed and Path(CONTROL_SOCK).exists()


def _connections():
    """Established TCP connections to the login (6999) and game (7000) ports, from /proc/net/tcp{,6}; None when unreadable."""
    n = 0
    seen = False
    for f in ("/proc/net/tcp", "/proc/net/tcp6"):
        try:
            rows = open(f).read().splitlines()[1:]
        except OSError:
            continue
        seen = True
        for r in rows:
            c = r.split()
            if len(c) > 3 and c[3] == "01" and c[1].rsplit(":", 1)[-1] in ("1B57", "1B58"):     # 6999, 7000
                n += 1
    return n if seen else None


def _players_online(ctx):
    """Accounts the game server may still hold, by the signals the editor's own online check uses: a character owned by a
    game session, a login presence token, or login_status <> 0 (login server / character select). Counts people at the login
    screen too, so a restart is never "nobody is online" while someone is signing in."""
    return int(_v(ctx, """(SELECT count(*) FROM accounts a WHERE a.login_status <> 0 OR a.login_presence_token IS NOT NULL
        OR EXISTS (SELECT 1 FROM character_base c WHERE c.account_id = a.id AND c.checkpoint_owner_id IS NOT NULL))"""))


def _who(ctx):
    """(count to confirm against, {accounts, connections}); the larger of the two signals is what the person must acknowledge."""
    accounts = _players_online(ctx)
    conns = _connections()
    return max(accounts, conns or 0), {"accounts": accounts, "connections": conns}


@M.get("server")
def server_settings(ctx):
    return {"realms":_q(ctx,"(SELECT json_agg(json_build_object('id',id,'name',name,'enabled',enabled) ORDER BY id) FROM server)"),
            "writable":bool(ctx.rb and ctx.rb.writable), "status":common.server_status(ctx.app),
            "control_available":_control_ok(ctx), "players_online":_who(ctx)[0], "players_detail":_who(ctx)[1],
            "jobs":_server_jobs()}


@M.get("server/status")
def server_status_view(ctx):
    """Read-only check: the service, the three listeners, readiness, and how many players are in the world."""
    st = common.server_status(ctx.app)
    ports = []
    for name, port in (("Login", 6999), ("Game", 7000), ("Management (local)", st.get("port") or 9090)):
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=2):
                ports.append({"name": name, "port": port, "open": True})
        except OSError:
            ports.append({"name": name, "port": port, "open": False})
    count, detail = _who(ctx)
    return {"status": st, "ports": ports, "players_online": count, "players_detail": detail, "control_available": _control_ok(ctx)}


@M.post("server/name")
def server_name(ctx):
    _need_writable(ctx)
    rid=_int(ctx.body.get("realm"),1,INT_MAX,"realm")
    if not _v(ctx,"EXISTS (SELECT 1 FROM server WHERE id = %d)"%rid):raise NotFound("No realm #%d"%rid)
    name=_text(ctx.body.get("name"),"server name",35,rx=r"^[ -~]+$")
    expected=ctx.body.get("expected")
    if not isinstance(expected,str): raise Bad("expected server name is required")
    return ctx.rows_write([common.scope("server","id = %d"%rid,pk=["id"],counters=[],ignore=["time_zone_revision","time_zone_id","time_zone_updated_at","time_zone_updated_by"])],
        "realm #%d display name: %s"%(rid,name),lambda before:[common.update_sql("server",{"id":rid},{"name":name},bump=False)],
        fields=["server.name"],advanced=True,applies="next_login",target="realm #%d"%rid,
        expected=[{"table":"server","where":{"id":rid},"values":{"name":expected}}])


def _server_jobs():
    root=Path(CONTROL_ROOT)
    try:
        files=sorted(root.glob("*.json"),key=lambda p:p.stat().st_mtime,reverse=True)[:10]
        return [{k:v for k,v in json.loads(p.read_text()).items() if k!="output"} for p in files if re.fullmatch(r"[a-f0-9]{32}\.json",p.name)]
    except (OSError,ValueError):return []


@M.get(r"server/job/([a-f0-9]{32})")
def server_job(ctx, job):
    try:doc=json.loads((Path(CONTROL_ROOT)/(job+".json")).read_text())
    except (OSError,ValueError):raise NotFound("No server-control job with that ID")
    if isinstance(doc.get("output"),str):doc["output"]=redact(doc["output"])
    if isinstance(doc.get("error"),str):doc["error"]=redact(doc["error"])
    return doc


@M.post("server/control")
def server_control(ctx):
    common.stage_refuse_action("Starting, stopping or restarting the game server happens")
    rb=_need_writable(ctx)
    if not _control_ok(ctx):raise Refused("Service controls are available only for the configured live game server")
    action=ctx.body.get("action")
    if action not in CONTROL_ACTIONS:raise Bad("Choose start, stop, restart, backup or logs")
    players,detail=_who(ctx)
    ack=ctx.body.get("acknowledge_players")
    if action in DISRUPTIVE and players>0:
        # The person must have seen the CURRENT number and ticked the box; otherwise nothing is sent.
        if ack is not True or ctx.body.get("players_seen")!=players:
            raise common.Conflict("%d player%s online now. Confirm again with this number to %s anyway; they will be disconnected."%(players,"" if players==1 else "s",action))
    request={"action":action}
    if action=="logs":request["lines"]=_int(ctx.body.get("lines",100),10,300,"log lines")
    job=uuid.uuid4().hex
    request["job"]=job
    if not CONTROL_LOCK.acquire(blocking=False):raise Refused("Another server operation is being sent; wait a moment")
    try:
        with socket.socket(socket.AF_UNIX,socket.SOCK_STREAM) as connection:
            connection.settimeout(5)
            connection.connect(CONTROL_SOCK)
            connection.sendall((json.dumps(request)+"\n").encode())
            with connection.makefile("rb") as response:result=json.loads(response.readline(4096))
    except (OSError,ValueError) as e:raise Refused("Server control unavailable (%s)"%type(e).__name__)
    finally:CONTROL_LOCK.release()
    if result.get("error"):raise Refused(redact(str(result["error"])))
    actor=getattr(common.ACTOR,"name",None) or "unknown editor session"
    note="by %s; %d player%s online when requested%s"%(actor,players,"" if players==1 else "s",
        "; acknowledged" if action in DISRUPTIVE and players>0 else "")
    change={"engine":"operation","id":"op-"+job,"time":common.now_iso(),"database":rb.db,"action":"game service "+action,
            "character":"godswar251.service","cid":None,"sql":[],"backup":None,"diff":{},"verify":{},"output":"job "+job+" "+note,
            "actor":actor,"actor_note":"the editor session name; not independently verified","players_online":players,"players_detail":detail,
            "undone":False,"no_undo":"Use the opposite service control; player data is saved by the game shutdown path."}
    ctx.app.changes.append(change);ctx.app._save_change(change)
    return {"job":result,"players_online":players,"players_detail":detail,"change":common.public_change(change)}


# =========================================================================== split-out sections (editor overhaul, Phase 1)
# Loot, Medusa, quests and GM monsters live in their own files (different owners); they register on this module's M
# and their names are re-exported here so W.<name> keeps working for other modules and tests.
from . import _world_loot, _world_medusa, _world_quests, _world_gm  # noqa: E402
for _m in (_world_loot, _world_medusa, _world_quests, _world_gm):
    for _k, _val in vars(_m).items():
        if (not _k.startswith('__') and not isinstance(_val, type(json)) and _k not in globals()
                and getattr(_val, '__module__', _m.__name__) == _m.__name__):
            globals()[_k] = _val
del _m, _k, _val
