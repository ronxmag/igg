#!/usr/bin/env python3
"""SOFTDEL-NAMES rig test (the admin 25 Nov, console eo8): a soft-deleted account's character names are free at once; account
Restore within the 30 days asks for a new name when someone took one meanwhile. Drives the editor's HTTP API and the
headless game client tools/r2client.py (the real login / create / enter-world packets) against a rig whose database is
a private copy with server migration 20261125_252:

  python3 -I tests/test_softdelete_names_rig.py --editor http://127.0.0.1:8827 \
      --psql "psql -h 127.0.0.1 -p 55496 -U admin" --db godswar_softnames \
      --login 127.0.0.1:51511 --game 127.0.0.1:51512 --tag 1 --i-know-this-database-is-a-copy

--tag makes the test's account and character names unique per run (sdo<tag>..., Sdh<tag>...). The bot registers its
accounts on first login (appsettings login.allowRegistration). Parts:
  A  name reserved while the account is live (create of the same name in another case -> result 5)
  B  editor soft delete: status 2, name_released_at set, the owner cannot log in
  C  another account creates the name (other case) -> result 1 and enters the world
  D  account Restore: name-check offers name2...; Restore without a name -> 409, nothing written; Restore with the
     suggestion renames + reclaims + restores in one change; Undo and Restore again
  E  the restored owner logs in and enters the world under the new name
  F  Undo of a soft delete after the name was reused is refused by the index and writes nothing; without reuse it works
  G  the nightly purge (tools/purge_account.py) removes a soft-deleted account; its full Restore comes back deleted with
     the names still free (no prompt); the account Restore then asks for the taken name
"""
import argparse, json, os, re, subprocess, sys, urllib.error, urllib.parse, urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
BOT = os.path.join(os.path.dirname(os.path.dirname(HERE)), "tools", "r2client.py")
ap = argparse.ArgumentParser()
ap.add_argument("--editor", required=True); ap.add_argument("--psql", required=True); ap.add_argument("--db", required=True)
ap.add_argument("--login", required=True); ap.add_argument("--game", required=True); ap.add_argument("--tag", required=True)
ap.add_argument("--backup-dir", default=""); ap.add_argument("--i-know-this-database-is-a-copy", action="store_true")
a = ap.parse_args()
if not a.i_know_this_database_is_a_copy:
    sys.exit("refusing: pass --i-know-this-database-is-a-copy (this test deletes, purges and renames accounts)")
html = urllib.request.urlopen(a.editor + "/").read().decode()
CSRF = re.search(r'name="csrf" content="([^"]+)"', html).group(1)
N = [0]; FAIL = []
M = "/api/m/character/"
T = a.tag
PW = "Rigpw" + T                      # rig-only test password (accounts registered by the bot on this copy)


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
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)[:500]), flush=True)
    if not ok: FAIL.append(msg)


def sql(q):
    return subprocess.check_output(a.psql.split() + ["-X", "-q", "-At", "-d", a.db, "-c", q], text=True).strip()


def bot(acct, role, create=False):
    """Run the headless client: log in, optionally create `role`, enter the world. Returns (output, result, entered)."""
    cmd = [sys.executable, "-I", BOT, acct, PW, role, a.login, "--game", a.game] + (["--create"] if create else []) + ["--quit"]
    p = subprocess.run(cmd, capture_output=True, text=True, timeout=90)
    out = p.stdout + p.stderr
    m = re.search(r"create role result=(\d+)", out)
    e = re.search(r"entered: objid=\d+ charid=(\d+) name=b'([^']*)'", out)
    lines = [l for l in out.splitlines() if re.search(r"login:|game login|create role|entered:|refused|rejected", l)]
    print("     bot %s/%s: %s" % (acct, role, " | ".join(x.split("] ", 1)[-1] for x in lines)[:400]), flush=True)
    return out, int(m.group(1)) if m else None, (int(e.group(1)), e.group(2)) if e else None


def char(cid):
    r = sql("select name || '|' || lifecycle_state || '|' || coalesce(name_released_at::text, '-') from character_base where id = %d" % cid)
    return r.split("|") if r else None


def acct_row(aid):
    return sql("select status || '|' || (select count(*) from account_deletions d where d.account_id = a.id) from accounts a where id = %d" % aid)


def owner(acct, role):
    """A bot-registered account with one character; returns (account id, character id)."""
    _o, res, ent = bot(acct, role, create=True)
    aid = int(sql("select id from accounts where username = '%s'" % acct))
    cid = int(sql("select id from character_base where account_id = %d and lifecycle_state = 'active'" % aid))
    return aid, cid, res, ent


# ---- A: the name is reserved while its account is live
oacct, takacct, prbacct = "sdo" + T, "sdt" + T, "sdp" + T
name = "Sdh" + T
aid, cid, res, ent = owner(oacct, name)
step("setup: %s (#%d) owns active character #%d %s and entered the world" % (oacct, aid, cid, name), res == 1 and ent and ent[1] == name, (res, ent))
_o, res, ent = bot(prbacct, name.upper(), create=True)
step("A: while %s is live, %s cannot be created (result 5 = 'Unavailable name')" % (oacct, name.upper()), res == 5, res)

# ---- B: soft delete in the editor
st, r = api(M + "account/%d/delete" % aid, {"confirm": oacct, "mode": "soft"})
step("B: editor soft delete -> 200, names freed listed", st == 200 and r.get("names_freed") == [name], (st, r))
soft_change = (r.get("change") or {}).get("id")
c = char(cid)
step("B: account status 2 with its deletion row; character still active with name_released_at set",
     acct_row(aid) == "2|1" and c[0] == name and c[1] == "active" and c[2] != "-", (acct_row(aid), c))
step("B: the change log names the freed names", "character names freed: " + name in (r.get("change") or {}).get("action", ""), r.get("change"))
o, res, ent = bot(oacct, name)
step("B: the deleted account cannot enter the game", ent is None, o[-300:])

# ---- C: another account takes the name
taker = name.upper()
_o, res, ent = bot(takacct, taker, create=True)
step("C: %s creates %s (the freed name, other case) -> result 1 and enters the world" % (takacct, taker), res == 1 and ent and ent[1] == taker, (res, ent))
tid = ent[0] if ent else 0

# ---- D: account Restore asks for a new name
st, chk = api(M + "account/%d/restore/name-check" % aid)
c0 = (chk.get("characters") or [{}])[0]
sug = c0.get("suggestion")
step("D: name-check: #%d %s is taken by #%d %s; suggestion %s" % (cid, name, tid, taker, sug),
     st == 200 and c0.get("id") == cid and (c0.get("taken_by") or {}).get("id") == tid and sug == name + "2" and chk.get("max") == 8, chk)
before = sql("select md5(string_agg(to_jsonb(c)::text, '|' order by id)) from character_base c") + acct_row(aid)
st, r = api(M + "account/%d/restore" % aid, {})
step("D: Restore without a new name -> 409 name_taken with the suggestion", st == 409 and
     ((r.get("name_taken") or {}).get("characters") or [{}])[0].get("suggestion") == sug, (st, r))
for bad in ("Sd", "Bad<", taker.lower(), "Toolongname"):
    st, r = api(M + "account/%d/restore" % aid, {"names": {str(cid): bad}})
    step("D: Restore with new name %r -> refused" % bad, st in (400, 409), (st, r))
step("D: the refusals wrote nothing", sql("select md5(string_agg(to_jsonb(c)::text, '|' order by id)) from character_base c") + acct_row(aid) == before)
st, r = api(M + "account/%d/restore" % aid, {"names": {str(cid): sug}})
step("D: Restore with %s -> 200, reported as renamed" % sug, st == 200 and r.get("renamed") == [{"id": cid, "from": name, "to": sug}], (st, r))
restore_change = (r.get("change") or {}).get("id")
step("D: account live again (status 0, no deletion row); #%d active as %s holding its name" % (cid, sug),
     acct_row(aid) == "0|0" and char(cid) == [sug, "active", "-"], (acct_row(aid), char(cid)))
step("D: the change log names the rename", "%s -> %s" % (name, sug) in (r.get("change") or {}).get("action", ""), r.get("change"))
step("D: %s keeps its name" % taker, char(tid) == [taker, "active", "-"], char(tid))
st, u = api("/api/undo", {"change": restore_change})
step("D: Undo of the Restore -> deleted again, old name, name released", st == 200 and acct_row(aid) == "2|1"
     and char(cid)[:2] == [name, "active"] and char(cid)[2] != "-", (st, u, acct_row(aid), char(cid)))
st, r = api(M + "account/%d/restore" % aid, {"names": {str(cid): sug}})
step("D: Restore again with %s -> 200" % sug, st == 200 and char(cid) == [sug, "active", "-"], (st, r, char(cid)))

# ---- E: the restored owner plays under the new name
_o, res, ent = bot(oacct, sug)
step("E: %s logs in and enters the world as #%d %s" % (oacct, cid, sug), ent == (cid, sug), ent)

# ---- F: Undo of a soft delete
uacct, uname = "sdu" + T, "Sdu" + T
uaid, ucid, res, ent = owner(uacct, uname)
st, r = api(M + "account/%d/delete" % uaid, {"confirm": uacct, "mode": "soft"})
uchange = (r.get("change") or {}).get("id")
_o, res, ent = bot("sdv" + T, uname.lower(), create=True)
step("F: setup: %s soft-deleted, %s taken by another account" % (uacct, uname.lower()), st == 200 and res == 1, (st, res))
# the account's own rows (another bot's character may still be saving its logout meanwhile)
snap = lambda: sql("select md5(string_agg(to_jsonb(c)::text, '|' order by id)) from character_base c where account_id = %d" % uaid) + acct_row(uaid)
before = snap()
st, u = api("/api/undo", {"change": uchange})
step("F: Undo of that soft delete is refused (the name index), nothing written", st != 200 and "ux_character_base_active_name_ci" in str(u)
     and snap() == before and acct_row(uaid) == "2|1", (st, u, snap(), before))
wacct, wname = "sdw" + T, "Sdw" + T
waid, wcid, res, ent = owner(wacct, wname)
st, r = api(M + "account/%d/delete" % waid, {"confirm": wacct, "mode": "soft"})
st, u = api("/api/undo", {"change": (r.get("change") or {}).get("id")})
step("F: Undo of a soft delete whose names nobody took -> account and name back", st == 200 and acct_row(waid) == "0|0"
     and char(wcid) == [wname, "active", "-"], (st, u, acct_row(waid), char(wcid)))

# ---- G: the nightly purge, then the full Restore and the account Restore
pacct, pname = "sdq" + T, "Sdq" + T
paid, pcid, res, ent = owner(pacct, pname)
st, r = api(M + "account/%d/delete" % paid, {"confirm": pacct, "mode": "soft"})
sql("update account_deletions set deleted_at = now() - interval '31 days', purge_after = now() - interval '1 minute' "
    "where account_id = %d" % paid)   # rig fixture: deleted 31 days ago, due now (ck_account_deletions_window)
if a.backup_dir:
    purge = [sys.executable, "-I", os.path.join(os.path.dirname(HERE), "tools", "purge_account.py"), "--id", str(paid),
             "--username", pacct, "--psql", a.psql, "--db", a.db, "--backup-dir", a.backup_dir]
    p = subprocess.run(purge + ["--dry-run"], capture_output=True, text=True, timeout=300)
    step("G: purge dry run: due, no blockers (exit 0)", p.returncode == 0, p.stdout + p.stderr)
    p = subprocess.run(purge, capture_output=True, text=True, timeout=300)
    print("     purge: " + (p.stdout + p.stderr).strip()[:300])
    step("G: purge removed the account and its character", p.returncode == 0 and sql("select count(*) from accounts where id = %d" % paid) == "0"
         and sql("select count(*) from character_base where id = %d" % pcid) == "0", p.stdout + p.stderr)
    _o, res, ent = bot("sdr" + T, pname.upper(), create=True)
    step("G: meanwhile another account creates %s" % pname.upper(), res == 1, res)
    st, fl = api(M + "full-deletes")
    b = next((x for x in fl.get("backups", []) if x["account_id"] == paid and not x.get("restored")), None)
    st, chk = api(M + "full-deletes/name-check?file=" + urllib.parse.quote(b["file"]))
    step("G: full-delete name-check: no prompt (the account comes back deleted, its names still free)", st == 200 and chk.get("characters") == [], chk)
    st, r = api(M + "full-deletes/restore", {"file": b["file"]})
    step("G: full Restore -> 200; account back deleted (status 2), character active, name released",
         st == 200 and acct_row(paid).startswith("2|") and char(pcid)[:2] == [pname, "active"] and char(pcid)[2] != "-", (st, r, acct_row(paid), char(pcid)))
    st, r = api(M + "account/%d/restore" % paid, {})
    step("G: account Restore then asks for a new name (409)", st == 409 and r.get("name_taken"), (st, r))
    st, r = api(M + "account/%d/restore" % paid, {"names": {str(pcid): pname + "2"}})
    step("G: account Restore with %s2 -> live, renamed" % pname, st == 200 and acct_row(paid) == "0|0" and char(pcid) == [pname + "2", "active", "-"],
         (st, r, acct_row(paid), char(pcid)))
print("%d checks, %d failed" % (N[0], len(FAIL)))
sys.exit(1 if FAIL else 0)
