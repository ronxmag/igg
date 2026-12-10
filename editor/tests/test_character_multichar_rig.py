#!/usr/bin/env python3
"""MULTICHAR rig test (the admin, 26 Nov: "also allow multiple characters under one account"). Delete, Restore and Swap in
the editor for an account with several characters, against an editor whose database is a private copy:

  python3 -I tests/test_character_multichar_rig.py --editor http://127.0.0.1:8830 \
      --psql "psql -h 127.0.0.1 -p 55496 -U admin" --db godswar_multichar --account mcprobe4 \
      --rates-reload http://127.0.0.1:51813/rates/reload --i-know-this-database-is-a-copy

--account  an offline account with exactly 4 active characters in realm 1 (levels below 55)

Checks: the account shows the server's effective limit and each character's slot; Delete frees a slot and Restore
brings the character back into the lowest free slot; with the limit full Restore is refused (nothing written) and Swap
deletes the character named in the confirmation and restores the other into the freed slot; no two active characters
of the account ever share a slot. Leaves the account with 4 active characters and the rates at 4 / 4."""
import argparse, json, re, subprocess, sys, urllib.error, urllib.request

if __name__ != "__main__":   # a rig script with required arguments, not a unit test: skip under unittest discover
    import unittest
    raise unittest.SkipTest("rig test: run it as a script against a database copy")

ap = argparse.ArgumentParser()
ap.add_argument("--editor", required=True); ap.add_argument("--psql", required=True); ap.add_argument("--db", required=True)
ap.add_argument("--account", required=True); ap.add_argument("--rates-reload", required=True)
ap.add_argument("--i-know-this-database-is-a-copy", action="store_true")
a = ap.parse_args()
if not a.i_know_this_database_is_a_copy:
    sys.exit("refusing: pass --i-know-this-database-is-a-copy (this test deletes and restores characters)")
html = urllib.request.urlopen(a.editor + "/").read().decode()
CSRF = re.search(r'name="csrf" content="([^"]+)"', html).group(1)
N = [0]; FAIL = []
M = "/api/m/character/"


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


def rates(slots, client):
    sql("update server_rates set value = %d where rate_key = 'account.character_slots'; "
        "update server_rates set value = %d where rate_key = 'account.character_slots_client_max'" % (slots, client))
    urllib.request.urlopen(urllib.request.Request(a.rates_reload, data=b"", method="POST"), timeout=10).read()


aid = int(sql("select id from accounts where username = '%s'" % a.account))


def chars():
    out = {}
    for line in sql("select id, name, lifecycle_state, character_slot from character_base where account_id = %d "
                    "and server_id = 1 order by id" % aid).splitlines():
        i, n, s, slot = line.split("|")
        out[n] = {"id": int(i), "state": s, "slot": int(slot)}
    return out


def distinct_slots():
    return sql("select count(*) = count(distinct character_slot) from character_base where account_id = %d and "
               "server_id = 1 and lifecycle_state = 'active'" % aid) == "t"


def account():
    st, r = api(M + "account/%d" % aid)
    return r if st == 200 else {"error": r}


rates(4, 4)
c = chars()
act = sorted((n for n, v in c.items() if v["state"] == "active"), key=lambda n: c[n]["slot"])
step("fixture: 4 active characters in slots 0..3", [c[n]["slot"] for n in act] == [0, 1, 2, 3], c)
acc = account()
step("account page: the effective limit 4 and every character's slot",
     acc.get("character_slots") == 4 and all("slot" in x for x in acc.get("characters", [])), acc.get("character_slots"))
B, C = act[1], act[2]

# ---- Delete frees a slot, Restore takes the lowest free one
st, r = api(M + "lifecycle/%d/delete" % c[B]["id"], {"confirm": B})
step("Delete %s (slot 1)" % B, st == 200 and chars()[B]["state"] == "deleted", (st, r))
st, r = api(M + "lifecycle/%d/restore" % c[B]["id"], {})
c2 = chars()
step("Restore %s while a slot is free -> active again in slot 1" % B,
     st == 200 and c2[B]["state"] == "active" and c2[B]["slot"] == 1, (st, r, c2.get(B)))
step("no two active characters share a slot", distinct_slots())

# ---- limit full: Restore refused, Swap by name
rates(3, 4)
acc = account()
step("account page follows the rates: min(3, 4) = 3", acc.get("character_slots") == 3, acc.get("character_slots"))
st, r = api(M + "lifecycle/%d/delete" % c[B]["id"], {"confirm": B})
step("Delete %s (3 of 3 left)" % B, st == 200 and chars()[B]["state"] == "deleted", (st, r))
before = sql("select md5(string_agg(to_jsonb(c)::text, '|' order by id)) from character_base c where account_id = %d" % aid)
st, r = api(M + "lifecycle/%d/restore" % c[B]["id"], {})
step("Restore with all 3 slots used -> refused, nothing written",
     st >= 400 and "3 of 3" in json.dumps(r) and before == sql(
         "select md5(string_agg(to_jsonb(c)::text, '|' order by id)) from character_base c where account_id = %d" % aid),
     (st, r))
free = sorted({0, 1, 2, 3} - {v["slot"] for n, v in chars().items() if v["state"] == "active" and n != C})[0]
st, chk = api(M + "lifecycle/%d/name-check?swap=1&with=%d" % (c[B]["id"], c[C]["id"]))
step("name-check for the swap with %s" % C, st == 200 and chk.get("taken_by") is None, (st, chk))
st, r = api(M + "lifecycle/%d/swap" % c[B]["id"], {"confirm": C})
c3 = chars()
step("Swap in %s for the named %s -> %s deleted, %s active in the lowest free slot %d" % (B, C, C, B, free),
     st == 200 and c3[C]["state"] == "deleted" and c3[B]["state"] == "active" and c3[B]["slot"] == free, (st, r, c3))
step("no two active characters share a slot", distinct_slots())
st, r = api(M + "lifecycle/%d/swap" % c[C]["id"], {"confirm": "Nobody"})
step("Swap naming no active character -> refused", st >= 400, (st, r))

# ---- back to 4 / 4: Restore the swapped-out one
rates(4, 4)
st, r = api(M + "lifecycle/%d/restore" % c[C]["id"], {})
c4 = chars()
step("Restore %s at 4 / 4 -> 4 active again" % C,
     st == 200 and sum(v["state"] == "active" for v in c4.values()) == 4 and distinct_slots(), (st, r, c4))
print("\n%d steps, %d failed" % (N[0], len(FAIL)))
sys.exit(1 if FAIL else 0)
