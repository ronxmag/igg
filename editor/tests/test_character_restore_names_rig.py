#!/usr/bin/env python3
"""CHARNAMES rig test (the admin, 25 Nov): restoring a deleted character, or a completely deleted account, whose name an
ACTIVE character took meanwhile. Runs against an editor whose database is a private copy:

  python3 -I tests/test_character_restore_names_rig.py --editor http://127.0.0.1:8823 \
      --psql "psql -h 127.0.0.1 -p 55496 -U postgres" --db godswar_ed_names --deleted 5 --taker 19 --spare 2 \
      --i-know-this-database-is-a-copy

--deleted  a deleted character inside its restore window, offline account, no other active character in its realm
--taker    the ACTIVE character (another account) that now has the deleted one's name (any case)
--spare    an active, offline character of a third account (renamed for a moment to take a name, then put back)

Checks: name-check reports the holder and a free suggestion; Restore without a new name is refused with 409 name_taken
and writes nothing; bad / taken new names get 400; Restore with the suggestion renames and restores in one change
(change log names it); Undo puts the old name and the deleted state back; then a COMPLETE account delete and Restore
where the name was taken in between: 409 name_taken, then Restore with a chosen name brings every row back under it.
Leaves the database as it found it except for the completely deleted account, which comes back under the new name
(the test says which)."""
import argparse, json, re, subprocess, sys, urllib.error, urllib.parse, urllib.request

ap = argparse.ArgumentParser()
ap.add_argument("--editor", required=True); ap.add_argument("--psql", required=True); ap.add_argument("--db", required=True)
ap.add_argument("--deleted", type=int, required=True); ap.add_argument("--taker", type=int, required=True)
ap.add_argument("--spare", type=int, required=True)
ap.add_argument("--i-know-this-database-is-a-copy", action="store_true")
a = ap.parse_args()
if not a.i_know_this_database_is_a_copy:
    sys.exit("refusing: pass --i-know-this-database-is-a-copy (this test restores, deletes and renames characters)")
html = urllib.request.urlopen(a.editor + "/").read().decode()
CSRF = re.search(r'name="csrf" content="([^"]+)"', html).group(1)
N = [0]; FAIL = []


def api(path, body=None):
    req = urllib.request.Request(a.editor + path, data=json.dumps(body).encode() if body is not None else None,
                                 method="POST" if body is not None else "GET",
                                 headers={"Content-Type": "application/json", "X-CSRF-Token": CSRF})
    try:
        with urllib.request.urlopen(req, timeout=180) as r:
            return r.status, json.loads(r.read())
    except urllib.error.HTTPError as e:
        raw = e.read()
        try: return e.code, json.loads(raw or b"null")
        except ValueError: return e.code, {"error": raw[:300].decode(errors="replace")}


def step(msg, ok, detail=""):
    N[0] += 1
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)[:400]), flush=True)
    if not ok: FAIL.append(msg)


def sql(q):
    return subprocess.check_output(a.psql.split() + ["-X", "-q", "-At", "-d", a.db, "-c", q], text=True).strip()


def row(cid):
    r = sql("select name || '|' || lifecycle_state || '|' || lifecycle_version from character_base where id = %d" % cid)
    return r.split("|") if r else None


M = "/api/m/character/"
dname, dstate, dver = row(a.deleted)
tname = row(a.taker)[0]
step("fixture: #%d %s is deleted and active #%d %s has its name (any case)" % (a.deleted, dname, a.taker, tname),
     dstate == "deleted" and tname.lower() == dname.lower() and row(a.taker)[1] == "active", (row(a.deleted), row(a.taker)))
aid = int(sql("select account_id from character_base where id = %d" % a.deleted))
tables_before = sql("select md5(string_agg((to_jsonb(c) - 'lifecycle_version')::text, '|' order by id)) from character_base c")

# ---- name-check
st, chk = api(M + "lifecycle/%d/name-check" % a.deleted)
sug = chk.get("suggestion") if st == 200 else None
step("name-check: taken by #%d, a suggestion, the 4-8 rule" % a.taker,
     st == 200 and (chk.get("taken_by") or {}).get("id") == a.taker and sug and 4 <= len(sug) <= 8 and chk.get("max") == 8, chk)
step("the suggestion is free among active characters (any case)",
     sug and sql("select count(*) from character_base where lifecycle_state = 'active' and lower(name) = lower('%s')" % sug) == "0", sug)

# ---- refusals write nothing
st, r = api(M + "lifecycle/%d/restore" % a.deleted, {})
step("Restore without a new name -> 409 name_taken", st == 409 and (r.get("name_taken") or {}).get("characters", [{}])[0].get("suggestion") == sug, (st, r))
for bad in ("Rb", "Toolongname", "Bad<", tname.swapcase(), tname):
    st, r = api(M + "lifecycle/%d/restore" % a.deleted, {"new_name": bad})
    if bad == tname and bad == dname:
        step("new_name equal to the old taken name -> 409", st == 409, (st, r))
    else:
        step("Restore with new name %r -> 400" % bad, st == 400, (st, r))
step("nothing written by the refusals", sql("select md5(string_agg((to_jsonb(c) - 'lifecycle_version')::text, '|' order by id)) from character_base c") == tables_before)

# ---- restore with the suggestion
st, r = api(M + "lifecycle/%d/restore" % a.deleted, {"new_name": sug})
step("Restore as %s -> 200" % sug, st == 200, (st, r))
change = (r.get("change") or {}).get("id")
nm, stt, ver = row(a.deleted)
realm_ver = sql("select character_lifecycle_version from account_realm r join character_base c on c.account_id = r.account_id "
                "and c.server_id = r.realm_id where c.id = %d" % a.deleted)
step("stored: #%d is active under %s with the account's new lifecycle version" % (a.deleted, sug),
     nm == sug and stt == "active" and ver == realm_ver, (row(a.deleted), realm_ver))
step("the change log names the rename", "restore deleted character %s as %s" % (dname, sug) in (r.get("change") or {}).get("action", ""), r.get("change"))
step("the response reports it", r.get("renamed") == {"id": a.deleted, "from": dname, "to": sug}, r.get("renamed"))
step("the active holder #%d keeps its name" % a.taker, row(a.taker)[0] == tname)
st, u = api("/api/undo", {"change": change})
step("Undo accepted", st == 200, u)
step("Undo: #%d is deleted again under %s" % (a.deleted, dname), row(a.deleted)[:2] == [dname, "deleted"], row(a.deleted))
# lifecycle_version is a counter: Undo moves it forward, never back (the server's versions only grow)
step("Undo: character_base as before (apart from the lifecycle_version counter)", sql("select md5(string_agg((to_jsonb(c) - 'lifecycle_version')::text, '|' order by id)) from character_base c") == tables_before)

# ---- completely deleted account whose character's name is taken in between
st, r = api(M + "lifecycle/%d/restore" % a.deleted, {"new_name": sug})       # the account needs an ACTIVE character
step("setup: restored as %s for the full-delete part" % sug, st == 200, (st, r))
user = sql("select username from accounts where id = %d" % aid)
st, plan = api(M + "account/%d/full-delete-plan" % aid)
if st != 200 or not plan.get("can_delete"):
    step("full delete possible for account #%d" % aid, False, plan)
    print("%d checks, %d failed" % (N[0], len(FAIL))); sys.exit(1)
st, r = api(M + "account/%d/full-delete" % aid, {"confirm": user})
step("account %s deleted completely" % user, st == 200 and sql("select count(*) from accounts where id = %d" % aid) == "0", (st, r))
st, fl = api(M + "full-deletes")
b = next((x for x in fl.get("backups", []) if x["account_id"] == aid and not x.get("restored")), None)
step("its backup is listed", b is not None, fl)
spare_old = row(a.spare)[0]
st, rn = api(M + "save/%d" % a.spare, {"values": {"name": sug.upper()}, "expected": {"name": spare_old}})
step("meanwhile #%d is renamed %s (takes the name, other case)" % (a.spare, sug.upper()), st == 200, rn)
st, chk = api(M + "full-deletes/name-check?file=" + urllib.parse.quote(b["file"]))
c0 = (chk.get("characters") or [{}])[0]
step("full name-check: #%d needs a new name, holder #%d, a suggestion" % (a.deleted, a.spare),
     st == 200 and c0.get("id") == a.deleted and (c0.get("taken_by") or {}).get("id") == a.spare and c0.get("suggestion"), chk)
st, r = api(M + "full-deletes/restore", {"file": b["file"]})
step("full Restore without names -> 409 name_taken, nothing back", st == 409 and r.get("name_taken") and
     sql("select count(*) from accounts where id = %d" % aid) == "0", (st, r))
st, r = api(M + "full-deletes/restore", {"file": b["file"], "names": {str(a.deleted): "Ab"}})
step("full Restore with a 2-character name -> 400", st == 400, (st, r))
new2 = c0.get("suggestion")
st, r = api(M + "full-deletes/restore", {"file": b["file"], "names": {str(a.deleted): new2}})
step("full Restore with %s -> 200" % new2, st == 200, (st, r))
step("account back, #%d active as %s" % (a.deleted, new2), sql("select count(*) from accounts where id = %d" % aid) == "1"
     and row(a.deleted)[:2] == [new2, "active"], row(a.deleted))
step("full Restore change log and note name the rename", "%s -> %s" % (sug, new2) in (r.get("change") or {}).get("action", "")
     and "Renamed" in r.get("note", ""), r)
st, u = api("/api/undo", {"change": rn["change"]["id"]})
step("put #%d back to %s" % (a.spare, spare_old), st == 200 and row(a.spare)[0] == spare_old, u)
print("note: account %s (#%d) stays restored with character #%d named %s" % (user, aid, a.deleted, new2))
print("%d checks, %d failed" % (N[0], len(FAIL)))
sys.exit(1 if FAIL else 0)
