#!/usr/bin/env python3
"""Unit test (launcher 1.1.0, the admin ml8): GET /api/launcher/status reports the multi-login switch; 503 when unreadable.
No database: a fake store answers.   python3 -I signup/test/test_launcher_status_unit.py
"""
import json, os, sys, threading, types
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(HERE), "app"))
for name in ("jinja2", "psycopg2", "psycopg2.pool"):
    sys.modules.setdefault(name, types.ModuleType(name))
sys.modules["psycopg2"].pool = sys.modules["psycopg2.pool"]
import gwsignup  # noqa: E402
FAIL = []
def step(msg, ok, detail=""):
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)))
    if not ok: FAIL.append(msg)
class Store:
    def __init__(self, rows=None, err=None): self.rows, self.err, self.calls = rows or [], err, 0
    def launcher_status_rows(self):
        self.calls += 1
        if self.err: raise self.err
        return self.rows
def run(store, cache=(0.0, None)):
    app = types.SimpleNamespace(store=store, launcher_status_cache=cache, launcher_status_lock=threading.Lock())
    app.text = lambda start, status, body, ct="": (start(status, ct), [body])[1]
    got = {}
    body = gwsignup.App.launcher_status(app, lambda s, ct: got.update(status=s, ct=ct))
    return got["status"], got["ct"], b"".join(body), app
s, ct, b, _ = run(Store([("account.multi_login", 1), ("account.multi_login_max_sessions", 3)]))
step("on: 200 json", s == 200 and ct == "application/json", (s, ct))
step("on: multi_login true, max 3", json.loads(b) == {"multi_login": True, "max_windows": 3}, b)
s, ct, b, _ = run(Store([("account.multi_login", 0), ("account.multi_login_max_sessions", 3)]))
step("off: multi_login false, max 1", json.loads(b) == {"multi_login": False, "max_windows": 1}, b)
s, ct, b, _ = run(Store([]))
step("no rows: off", json.loads(b)["multi_login"] is False, b)
s, ct, b, _ = run(Store([("account.multi_login", 1), ("account.multi_login_max_sessions", 50)]))
step("max clamped to 8", json.loads(b)["max_windows"] == 8, b)
s, ct, b, _ = run(Store(err=RuntimeError("no view")))
step("error: 503 json, not cached", s == 503 and b"unavailable" in b, (s, b))
st = Store([("account.multi_login", 1)])
_, _, _, app = run(st)
gwsignup.App.launcher_status(app, lambda s, ct: None)
step("second read within 15 s comes from the cache", st.calls == 1, st.calls)
sql = open(os.path.join(os.path.dirname(HERE), "sql", "signup-db.sql")).read()
step("signup-db.sql creates and grants the view",
     "signup.public_launcher_status" in sql and "GRANT SELECT ON signup.public_launcher_status" in sql)
print("FAILED: %d" % len(FAIL) if FAIL else "all ok"); sys.exit(1 if FAIL else 0)
