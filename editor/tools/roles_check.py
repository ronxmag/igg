#!/usr/bin/env python3
"""Signed-in check of the editor roles (modules/_roles.py) over real HTTP, on a scratch database of the release rig.

    python3 -I editor/tools/roles_check.py --db gw_edsmoke_<stamp> [--port 18799]

The scratch database must already have accounts.editor_role (schema/editor_role.sql). Makes two throwaway editor
accounts (one gm, one controller; random names and passwords, never printed), starts this checkout's editor with
--account-auth like live (tools/smoke.py does the set-up), and checks:
  * the GM is refused (403) on controller routes: a rates save (module and old /api route), reading player mail, the
    role grant, a password reset, an account delete, a mass gift, server control, undo of a non-character change;
  * the GM passes the gate on GM routes (a 400 from the route's own checks, not 403);
  * the controller passes the gate on controller routes (400 from the route's own checks, not 403);
  * the controller makes the GM a controller and back through accounts/<id>/editor-role, and the GM's very next
    request sees the new role; a controller cannot lower their own role.
Nothing is saved except the two role changes on the throwaway GM account; both accounts are deleted at the end.
Exit 0 = all ok.
"""
import argparse
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import smoke as SM   # noqa: E402


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--db", required=True, help="scratch database (gw_edsmoke_...) with accounts.editor_role")
    p.add_argument("--port", type=int, default=18799)
    p.add_argument("--pg-port", type=int, default=55496)
    a = p.parse_args()
    if not a.db.startswith(SM.DB_PREFIX):
        p.error("--db must be a scratch database (%s...)" % SM.DB_PREFIX)
    ns = argparse.Namespace(dump=None, db=a.db, keep_db=True, pg_host="127.0.0.1", pg_port=a.pg_port,
                            pg_user=os.environ.get("USER") or "postgres", role="gweditor", port=a.port, editor_dir=os.path.dirname(HERE),
                            gwadmin_dir=None, mgmt=None, graphics_out=None, workdir=None, timeout=60, start_timeout=90,
                            selftest=False, only=None, json=None)
    s = SM.Smoke(ns)
    pg = s.pg
    have = pg.sql(a.db, "SELECT count(*) FROM information_schema.columns WHERE table_name = 'accounts' AND column_name = 'editor_role'")
    if have.strip() != "1":
        print("the database has no accounts.editor_role: apply schema/editor_role.sql first", file=sys.stderr)
        return 2
    users = {}
    fails = []
    try:
        for role in ("gm", "controller"):
            s.add_admin(a.db)
            db, aid, user, pw = s.admin
            pg.sql(a.db, "UPDATE accounts SET editor_role = %s WHERE id = %d" % (SM.lit(role), aid))
            users[role] = {"id": aid, "user": user, "pw": pw}
        s.admin = None
        s.start_editor(a.db)
        clients = {}
        for role, u in users.items():
            c = SM.Client(a.port, 60)
            st, hdr, _, _ = c.request("POST", "/auth/login", body=json.dumps({"username": u["user"], "password": u["pw"]}),
                                      headers={"Origin": SM.ORIGIN, "Content-Type": "application/json"}, auth=False)
            m = re.search(r"%s=([^;]+)" % re.escape(SM.COOKIE), hdr.get("set-cookie", ""))
            if not m:
                raise SystemExit("sign-in failed for the %s account (HTTP %s)" % (role, st))
            c.cookie = m.group(1)
            _, _, page, _ = c.get("/")
            c.csrf = re.search(rb'name="csrf" content="([^"]+)"', page).group(1).decode()
            clients[role] = c

        def call(role, method, path, body=None):
            c = clients[role]
            hd = {"Origin": SM.ORIGIN, "Content-Type": "application/json", "X-CSRF-Token": c.csrf}
            st, _, data, _ = c.request(method, path, body=json.dumps(body or {}) if method == "POST" else None, headers=hd)
            try:
                return st, json.loads(data)
            except ValueError:
                return st, {}

        def check(label, ok, got):
            print("%-4s %s%s" % ("ok" if ok else "FAIL", label, "" if ok else "  (got %s)" % (got,)))
            if not ok:
                fails.append(label)

        gid, cid = users["gm"]["id"], users["controller"]["id"]
        st, d = call("gm", "GET", "/api/m")
        check("GM sees role gm in the module list", d.get("role") == "gm", d.get("role"))
        st, d = call("controller", "GET", "/api/m")
        check("controller sees role controller", d.get("role") == "controller", d.get("role"))
        st, _ = call("gm", "GET", "/api/m/hub/maps")
        check("GM may look at the map hub (200)", st == 200, st)
        refused = [("POST", "/api/m/rates/save"), ("POST", "/api/rates/save"), ("GET", "/api/m/mail/search"),
                   ("POST", "/api/m/accounts/%d/editor-role" % gid), ("POST", "/api/m/accounts/%d/editor-admin" % gid),
                   ("POST", "/api/m/accounts/%d/password" % gid), ("POST", "/api/m/character/account/%d/delete" % gid),
                   ("POST", "/api/m/world/events/gift"), ("POST", "/api/m/login_awards/chest/send"),
                   ("POST", "/api/m/operations/control"), ("POST", "/api/m/world/gm/spawn/create"),
                   ("POST", "/api/m/staged/apply"), ("POST", "/api/account"), ("POST", "/api/undo"),
                   ("POST", "/api/m/gm_console/run")]
        for meth, path in refused:
            body = {"sub": "set-password"} if path == "/api/account" else {"change": "nope"} if path == "/api/undo" else {}
            st, d = call("gm", meth, path, body)
            check("GM refused: %s %s (403)" % (meth, path), st == 403 and d.get("refused"), st)
        for meth, path in [("POST", "/api/m/accounts/create"), ("POST", "/api/m/accounts/%d/ban" % gid), ("POST", "/api/m/mail/send")]:
            st, _ = call("gm", meth, path, {})
            check("GM passes the gate: %s %s (not 403)" % (meth, path), st not in (403, 401, 500), st)
        for meth, path in [("POST", "/api/m/rates/save"), ("GET", "/api/m/mail/search"), ("POST", "/api/m/world/events/gift")]:
            st, _ = call("controller", meth, path, {})
            check("controller passes the gate: %s %s (not 403)" % (meth, path), st not in (403, 401, 500), st)
        st, d = call("controller", "POST", "/api/m/accounts/%d/editor-role" % gid, {"role": "controller", "expected": "gm"})
        check("controller makes the GM a controller (200)", st == 200, (st, d.get("error")))
        st, d = call("gm", "GET", "/api/m")
        check("the GM's next request has role controller", d.get("role") == "controller", d.get("role"))
        st, _ = call("gm", "POST", "/api/m/rates/save", {})
        check("now passes the rates gate (not 403)", st != 403, st)
        st, d = call("controller", "POST", "/api/m/accounts/%d/editor-role" % gid, {"role": "gm", "expected": "controller"})
        check("controller sets the role back to gm (200)", st == 200, (st, d.get("error")))
        st, d = call("gm", "POST", "/api/m/rates/save", {})
        check("refused again at once (403)", st == 403, st)
        st, d = call("controller", "POST", "/api/m/accounts/%d/editor-role" % cid, {"role": "gm", "expected": "controller"})
        check("a controller cannot lower their own role (400)", st == 400, (st, d.get("error")))
        log = s.tail(400)
        check("no traceback in the editor log", "Traceback" not in log, "traceback")
    finally:
        s.stop()
        for u in users.values():
            pg.sql(a.db, "DELETE FROM accounts WHERE id = %d AND username = %s" % (u["id"], SM.lit(u["user"])))
    print("%d failed" % len(fails) if fails else "ALL OK")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
