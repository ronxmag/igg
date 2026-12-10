#!/usr/bin/env python3
"""Unit test (CHARNAMES, the admin 25 Nov): character names when restoring. Deleted characters never hold a name; restoring
one whose name an ACTIVE character took meanwhile needs a new name (typed, or the old name with the first free number
on the end), checked like the game's create screen (4-8 characters) and case-insensitively against active characters,
written in the same transaction as the restore and named in the change log. Fake editor context: no database, no server.

    python3 -I tests/test_character_names_unit.py
"""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
from modules import character as CH  # noqa: E402
from modules import common  # noqa: E402
from modules.common import Bad, NameTaken  # noqa: E402
import subprocess  # noqa: E402

FAIL = []


def step(msg, ok, detail=""):
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)[:500]))
    if not ok:
        FAIL.append(msg)


# characters: id -> (account, name, state)
CHARS = {
    1: (10, "Alphaxy", "active"),
    2: (11, "Bravox", "deleted"),     # deleted: holds nothing
    3: (12, "bravox", "active"),      # took Bravox's name (other case) after the delete
    4: (13, "Bravox2", "active"),     # so the first free number is 3
    5: (14, "Freeman", "deleted"),     # deleted, name free
    6: (14, "Mage", "active"),        # same account as 5: the swap partner
    7: (15, "Mage", "deleted"),       # name taken only by 6
    8: (16, "Longname", "deleted"),
    9: (17, "LONGNAME", "active"),
}


class PG:
    def __init__(self):
        self.sql = []

    def json(self, sql, timeout=None):
        self.sql.append(sql)
        assert "NOT IN (NULL)" not in sql, "NOT IN (NULL) matches no row at all: " + sql
        # SOFTDEL-NAMES: the holder query skips released names (to_jsonb(c) ->> 'name_released_at'); no fixture is released
        m = re.search(r"c\.lifecycle_state = 'active' AND \(to_jsonb\(c\) ->> 'name_released_at'\) IS NULL AND lower\(c\.name\) = "
                      r"lower\('((?:[^']|'')*)'\) AND c\.id NOT IN \(([^)]*)\)", sql)
        if m:
            name, ex = m.group(1).replace("''", "'").lower(), {int(x) for x in m.group(2).split(",")}
            hit = [(i, c) for i, c in sorted(CHARS.items()) if c[2] == "active" and c[1].lower() == name and i not in ex]
            return {"id": hit[0][0], "name": hit[0][1][1]} if hit else None
        m = re.search(r"json_agg\(lower\(c\.name\)\).*name_released_at'\) IS NULL AND lower\(c\.name\) LIKE '((?:[^']|'')*)' AND c\.id NOT IN \(([^)]*)\)", sql)
        if m:
            pre = m.group(1).replace("''", "'").rstrip("%").replace("\\_", "_").replace("\\%", "%").replace("\\\\", "\\")
            ex = {int(x) for x in m.group(2).split(",")}
            return [c[1].lower() for i, c in CHARS.items() if c[2] == "active" and c[1].lower().startswith(pre) and i not in ex]
        raise AssertionError("unexpected SQL: " + sql[:300])


class RB:
    def __init__(self):
        self.pg = PG()
        self.writable = True


class Ctx:
    def __init__(self, body=None, q=None):
        self.rb = RB()
        self.body = dict(body or {})
        self._q = q or {}
        self.writes = []

    def need_rb(self):
        return self.rb

    def q(self, k):
        return self._q.get(k)

    def rows_write(self, scope, action, build, **kw):
        stmts = build({})
        self.writes.append({"scope": scope, "action": action, "stmts": stmts, "kw": kw})
        return {"change": {"id": "x"}}


def fake_account(ctx, aid):
    chars = [{"id": i, "name": c[1], "state": c[2], "realm": 1, "restorable": c[2] == "deleted", "online": False}
             for i, c in sorted(CHARS.items()) if c[0] == int(aid)]
    return {"id": int(aid), "username": "acct%d" % aid, "online": False, "characters": chars}


def fake_char_account(ctx, cid):
    c = CHARS[int(cid)]
    return {"id": int(cid), "account_id": c[0], "name": c[1], "state": c[2]}


CH._account = fake_account
CH._char_account = fake_char_account


def call(fn, ctx, *a):
    try:
        return fn(ctx, *a), None
    except (Bad, NameTaken, common.Refused) as e:
        return None, e


pg = PG()
# ---- the create-screen rule
for name, ok in [("Abcd", True), ("Abcdefgh", True), ("Abc", False), ("Abcdefghi", False), ("Ab cd", True), (" Abcd", True),
                 ("Ab$d", False), ("Abc ", False), ("Alphaxy", False), ("ALPHAXY", False), ("Bravox", False), ("Freeman", True)]:
    clean, why = CH._new_name_problem(pg, name)
    step("new name %r %s" % (name, "accepted" if ok else "refused"), (why is None) == ok, why)
step("a deleted character's name is free for a new name (Freeman is only held by deleted #5)", CH._new_name_problem(pg, "freeman")[1] is None)
step("excluding the character itself frees its own name", CH._new_name_problem(pg, "Alphaxy", [1])[1] is None)

# ---- suggestions: old name + first free number, cut to 8 characters, any case
step("suggest Bravox -> Bravox3 (bravox and Bravox2 active)", CH._suggest_name(pg, "Bravox") == "Bravox3", CH._suggest_name(pg, "Bravox"))
step("suggest Longname -> Longnam2 (8-character limit)", CH._suggest_name(pg, "Longname") == "Longnam2", CH._suggest_name(pg, "Longname"))
step("suggest skips names chosen in the same restore", CH._suggest_name(pg, "Bravox", also=["bravox3"]) == "Bravox4")
step("suggest pads a short legacy name to 4 characters", len(CH._suggest_name(pg, "Al")) >= 4, CH._suggest_name(pg, "Al"))
p2 = PG()
CH._suggest_name(p2, "Ab_c")
step("LIKE pattern escapes _ (3-character prefix: every candidate starts with it)", "LIKE 'ab\\_%'" in p2.sql[-1], p2.sql[-1])

# a two-digit tail cuts the base to 6 characters: names like Abcdef10 must still be seen as taken
CHARS[30] = (30, "Abcdefgh", "active")
for n in range(2, 11):
    CHARS[30 + n] = (30 + n, ("Abcdefgh"[:8 - len(str(n))] + str(n)), "active")
step("suggest past a two-digit tail (Abcdef10 taken -> Abcdef11)", CH._suggest_name(PG(), "Abcdefgh") == "Abcdef11", CH._suggest_name(PG(), "Abcdefgh"))
for n in range(0, 11):
    CHARS.pop(30 + n, None)

# ---- restore SQL: rename first, in the same DO block, then the server's checks
sql = CH._restore_sql(11, 2, "Bravox3")
step("restore SQL renames the deleted row before the name check", sql.index("SET name = 'Bravox3'") < sql.index("ux_character_base_active_name_ci"), sql[:300])
step("restore SQL is one DO block (rename and restore commit together)", sql.count("DO $gwr$") == 1 and sql.rstrip().endswith("END $gwr$"))
step("restore SQL without a new name is unchanged", "SET name" not in CH._restore_sql(11, 2))
step("restore SQL quotes the name", "O''Ne" in CH._restore_sql(11, 2, "O'Ne"))

# ---- route: restore when the name is taken (any case) and no new name -> 409 name_taken with a suggestion
c = Ctx({})
r, e = call(CH.lifecycle, c, "2", "restore")
step("restore of Bravox (bravox active) without a new name -> NameTaken, nothing written", isinstance(e, NameTaken) and not c.writes, e)
if isinstance(e, NameTaken):
    status, body = common.guarded(lambda: (_ for _ in ()).throw(e))
    info = body.get("name_taken") or {}
    ch = (info.get("characters") or [{}])[0]
    step("409 body carries the taken-by character, the suggestion and the rule",
         status == 409 and ch.get("taken_by", {}).get("id") == 3 and ch.get("suggestion") == "Bravox3"
         and info.get("min") == 4 and info.get("max") == 8, (status, body))
# with a new name: one write, rename inside the restore block, change log names both
c = Ctx({"new_name": " Bravox3 "})
r, e = call(CH.lifecycle, c, "2", "restore")
w = c.writes[0] if c.writes else {}
step("restore with new name writes once", e is None and len(c.writes) == 1, e)
step("restore with new name: rename is in the restore block", w and any("SET name = 'Bravox3'" in s and "lifecycle_state = 'active'" in s for s in w["stmts"]), w.get("stmts"))
step("change log says restored as the new name", w and "restore deleted character Bravox as Bravox3" in w["action"], w.get("action"))
step("Undo scope covers the character row (the old name comes back)", w and any(s["table"] == "character_base" and "2" in s["where"] for s in w["scope"]))
step("response reports the rename", r and r.get("renamed") == {"id": 2, "from": "Bravox", "to": "Bravox3"}, r)
# bad new names
for bad, why in [("Rb", "too short"), ("Bravox123", "too long"), ("Rb$t", "bad character"), ("BRAVOX2", "taken (other case)"), ("Alphaxy", "taken")]:
    c = Ctx({"new_name": bad})
    r, e = call(CH.lifecycle, c, "2", "restore")
    step("restore with new name %r refused (%s), nothing written" % (bad, why), isinstance(e, Bad) and not c.writes, e)
# name free -> restore as before, no rename
c = Ctx({})
r, e = call(CH.lifecycle, c, "5", "restore")
w = c.writes[0] if c.writes else {}
step("restore of Freeman (name free) needs no new name", e is None and w and not any("SET name" in s for s in w["stmts"])
     and w["action"] == "restore deleted character Freeman", (e, w.get("action")))
# new name equal to the old one counts as no new name
c = Ctx({"new_name": "Bravox"})
step("new_name equal to the old taken name still asks", isinstance(call(CH.lifecycle, c, "2", "restore")[1], NameTaken))

# ---- name-check route
r, e = call(CH.lifecycle_name_check, Ctx(), "2")
step("name-check Bravox -> taken by #3, suggestion Bravox3", e is None and r["taken_by"]["id"] == 3 and r["suggestion"] == "Bravox3", (r, e))
r, e = call(CH.lifecycle_name_check, Ctx(), "5")
step("name-check Freeman -> free", e is None and r["taken_by"] is None and r["suggestion"] is None, (r, e))
r, e = call(CH.lifecycle_name_check, Ctx(q={"swap": "1"}), "7")
step("name-check with swap: only the partner... (#7 Mage is account 15, partner none) -> taken by #6", e is None and r["taken_by"]["id"] == 6, (r, e))
step("name-check of an active character is refused", isinstance(call(CH.lifecycle_name_check, Ctx(), "1")[1], Bad))

r, e = call(CH.lifecycle_name_check, Ctx(q={"swap": "0"}), "7")
step("name-check swap=0 is not a swap", e is None and r["taken_by"]["id"] == 6, (r, e))

# ---- a name taken between the check and the write -> 409 name_taken, not a bare database error
class RaceCtx(Ctx):
    def rows_write(self, scope, action, build, **kw):
        raise common.RebornError("ERROR:  gwadmin: an active character already has this name (ux_character_base_active_name_ci)")


CHARS[3] = (12, "elsewhere", "active")          # the check sees the name free ...
c = RaceCtx({})
orig_holder = CH._active_holder
calls = []


def racing_holder(pg, name, exclude=()):
    calls.append(name)
    if len(calls) == 1:
        return None                              # ... at the check
    CHARS[3] = (12, "bravox", "active")          # ... and someone takes it before the write
    return orig_holder(pg, name, exclude)


CH._active_holder = racing_holder
r, e = call(CH.lifecycle, c, "2", "restore")
CH._active_holder = orig_holder
step("race: the write's name clash becomes 409 name_taken with a suggestion", isinstance(e, NameTaken)
     and e.info["characters"][0]["suggestion"] == "Bravox3", e)
c = RaceCtx({})
CHARS[3] = (12, "bravox", "active")

# ---- swap: the swapped-out active character does not hold its name
CHARS[20] = (14, "Mageold", "deleted")
CHARS[6] = (14, "Mageold", "active")      # partner has the same name as the deleted one being swapped in (case)
c = Ctx({"confirm": "Mageold"})
r, e = call(CH.lifecycle_swap, c, "20")
w = c.writes[0] if c.writes else {}
step("swap: partner's own name does not block (it is deleted in the same transaction)", e is None and w and not any("SET name" in s for s in w["stmts"]), e)
CHARS[6] = (14, "Mage", "active")
CHARS[21] = (14, "Alphaxy", "deleted")
del CHARS[20]
c = Ctx({"confirm": "Mage"})
r, e = call(CH.lifecycle_swap, c, "21")
step("swap: a name held by another account asks for a new name", isinstance(e, NameTaken) and not c.writes, e)
c = Ctx({"confirm": "Mage", "new_name": "Alphax2"})
r, e = call(CH.lifecycle_swap, c, "21")
w = c.writes[0] if c.writes else {}
step("swap with new name: tombstone, then rename + restore, change log names it",
     e is None and w and "SET lifecycle_state = 'deleted'" in w["stmts"][1] and "SET name = 'Alphax2'" in w["stmts"][2]
     and "restore Alphaxy as Alphax2" in w["action"], (e, w.get("action")))
del CHARS[21]

# ---- rename (Character sheet): deleted characters do not hold names any more
base = {"name": "Freeman2", "GM": 0}
pg = PG()


class VCtx:
    rb = RB()


def rename_error(name):
    """The name rule's refusal, or None when the name passed (later sheet limits need more fields: not this test's)."""
    try:
        CH._validate(VCtx(), 99, {"name": name}, dict(base), {})
    except Bad as e:
        return str(e)
    except KeyError:
        return None
    return None


err = rename_error("Bravox")
step("rename to a name an active character has in another case is refused", err and "taken by character #3" in err, err)
step("rename to a name only a deleted character had is allowed (CHARNAMES)", rename_error("Freeman") is None, rename_error("Freeman"))

# ---- full-delete restore: backup characters whose names were taken
doc = {"account_id": 30, "username": "gone1", "characters": [
    {"id": 40, "name": "Bravox", "state": "active"}, {"id": 41, "name": "Alphaxy", "state": "deleted"},
    {"id": 42, "name": "Freebie", "state": "active"}],
    "tables": [{"table": "public.character_base", "rows": 3, "columns": ["id", "name"],
                "json": json.dumps([{"id": 40, "name": "Bravox"}, {"id": 41, "name": "Alphaxy"}, {"id": 42, "name": "Freebie"}])}]}
pg = PG()
try:
    CH._full_restore_names(pg, doc, {})
    e = None
except NameTaken as x:
    e = x
info = getattr(e, "info", {})
step("full restore: only the ACTIVE backup character with a taken name needs a new one",
     e is not None and [c["id"] for c in info.get("characters", [])] == [40] and info["characters"][0]["suggestion"] == "Bravox3", info)
ren = CH._full_restore_names(pg, doc, {"40": "Brnew"})
step("full restore with a chosen name -> {40: (Bravox, Brnew)}", ren == {40: ("Bravox", "Brnew")}, ren)
for bad in ["Rb", "Freebie", "ALPHAXY"]:
    try:
        CH._full_restore_names(pg, doc, {"40": bad})
        e = None
    except (Bad, NameTaken) as x:
        e = x
    step("full restore refuses chosen name %r" % bad, isinstance(e, Bad), e)
d2 = CH._rename_in_backup(doc, ren)
rows = json.loads(d2["tables"][0]["json"])
step("backup rows are renamed in memory before the insert", rows[0]["name"] == "Brnew" and rows[1]["name"] == "Alphaxy", rows)
step("the backup document itself is not changed", json.loads(doc["tables"][0]["json"])[0]["name"] == "Bravox")

# ---- the page's check (character.js nameProblem) and this one agree
js = open(os.path.join(os.path.dirname(HERE), "static", "modules", "character.js"), encoding="utf-8").read()
rx = re.search(r"!/(\^\[A-Za-z0-9_.*?\$)/\.test\(s\)", js).group(1)
cases = ["Abcd", "Abcdefgh", "Abc", "Abcdefghi", "Ab cd", " Abcd ", "Ab$d", "Abc ", "A.b-c_d", "Ab  cd", "_abc", "abc.", "Tr\u00e9s1", ""]
node = subprocess.run(["node", "-e", "const rx=new RegExp(process.argv[1]);const c=JSON.parse(process.argv[2]);"
                       "console.log(JSON.stringify(c.map(v=>{const s=v.trim();return s.length>=4&&s.length<=8&&rx.test(s);})))",
                       rx, json.dumps(cases)], capture_output=True, text=True)
js_ok = json.loads(node.stdout or "null")
py_ok = [CH.CREATE_NAME_MIN <= len(v.strip()) <= CH.CREATE_NAME_MAX and bool(CH.CHAR_NAME_RX.match(v.strip())) for v in cases]
step("page and server accept the same new names (%d cases)" % len(cases), js_ok == py_ok, (cases, js_ok, py_ok, node.stderr[:200]))

print("\n%s: %d failed" % ("FAIL" if FAIL else "PASS", len(FAIL)))
sys.exit(1 if FAIL else 0)
