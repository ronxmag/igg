"""Staged changes (editor overhaul, Phase 1): capture before any write, replay with the guard checked again,
dated items applied by the job (late ones too), character edits never staged. Run: python3 tests/test_staging_unit.py"""
import datetime
import json
import os
import shutil
import sys
import tempfile
import types
import unittest

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
from modules import common as C  # noqa: E402
from modules import _staging as SG  # noqa: E402

STATE = {"value": 1, "version": "v1", "writes": 0}
M = C.module("zzstagetest", "Stage test", status="ready")
C.STAGEABLE.add("zzstagetest")


@M.post("save")
def save(ctx):
    if ctx.body.get("version") != STATE["version"]:
        raise C.Conflict("changed since you read it")
    try:                                   # a page's broad handler must not swallow the capture
        C.stage_point("rows", ctx.body.get("applies", "after_restart"), target="test row", action="set value",
                      tables=ctx.body.get("tables", ["monster_loot_rules"]))
    except Exception:  # noqa: BLE001
        raise AssertionError("StageCapture was caught by 'except Exception'")
    STATE["value"] = ctx.body["value"]
    STATE["writes"] += 1
    STATE["version"] = "v%d" % (STATE["writes"] + 1)
    return {"change": {"id": "ch-%d" % STATE["writes"]}}


@M.post("preview")
def preview(ctx):
    return {"preview": ctx.body.get("value")}


@M.post("rawsql")
def rawsql(ctx):
    """a route that writes straight through psql, skipping every capture point (the backstop must stop it)"""
    from reborn import Psql
    Psql(["true"], "nodb").run("SELECT 1")               # a read is not stopped
    Psql(["true"], "nodb").run("-- comment\nBEGIN;\nUPDATE t SET x = 1;\nCOMMIT;")
    STATE["writes"] += 1
    return {}


@M.post("restart")
def restart(ctx):
    C.stage_refuse_action("Restarting happens")
    return {}


@M.post("char")
def char(ctx):
    C.stage_refuse_character()
    return {}


class Staging(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.app = types.SimpleNamespace(a=types.SimpleNamespace(backup_dir=self.tmp), changes=[], reborn=None)
        STATE.update(value=1, version="v1", writes=0)
        self._port = C.mgmt_port
        C.mgmt_port = lambda app: None

    def tearDown(self):
        C.mgmt_port = self._port
        shutil.rmtree(self.tmp)

    def stage(self, when="draft", at=None, **body):
        b = dict({"version": STATE["version"], "value": 5}, **body)
        b["_stage"] = {"when": when, "at": at}
        return C.dispatch(self.app, "POST", "zzstagetest/save", {}, b)

    def test_draft_writes_nothing(self):
        st, obj = self.stage()
        self.assertEqual(st, 202)
        self.assertEqual(STATE["writes"], 0)
        self.assertEqual(obj["staged"]["status"], "draft")
        self.assertEqual(obj["staged"]["lane"], "restart")
        self.assertNotIn("_stage", json.dumps(SG.get(self.app, obj["staged"]["id"])["body"]))

    def test_apply_replays_and_writes(self):
        sid = self.stage()[1]["staged"]["id"]
        r = SG.apply(self.app, sid, actor="tester")
        self.assertEqual(r["status"], "applied")
        self.assertEqual((STATE["value"], STATE["writes"]), (5, 1))
        self.assertIn("live after the next restart", r["history"][-1]["what"])

    def test_changed_since_staged_is_not_forced(self):
        sid = self.stage()[1]["staged"]["id"]
        STATE["version"] = "someone-else"
        r = SG.apply(self.app, sid)
        self.assertEqual(r["status"], "stale")
        self.assertEqual(STATE["writes"], 0)

    def test_reads_pass_through_in_stage_mode(self):
        st, obj = C.dispatch(self.app, "POST", "zzstagetest/preview", {}, {"value": 3, "_stage": {"when": "draft"}})
        self.assertEqual((st, obj), (200, {"preview": 3}))
        self.assertEqual(SG.load_all(self.app), [])

    def test_character_edits_refused(self):
        st, obj = C.dispatch(self.app, "POST", "zzstagetest/char", {}, {"_stage": {"when": "draft"}})
        self.assertEqual(st, 403)
        self.assertIn("cannot be staged", obj["error"])

    def test_not_stageable_module_refused(self):
        st, obj = C.dispatch(self.app, "POST", "character/save/1", {}, {"_stage": {"when": "draft"}})
        self.assertEqual(st, 400)

    def test_dated_item_applied_by_job(self):
        at = (SG.utcnow() + datetime.timedelta(minutes=5)).isoformat()
        sid = self.stage("at", at, applies="hot_reload", tables=["server_rates"])[1]["staged"]["id"]
        self.assertEqual(SG.get(self.app, sid)["lane"], "hot")
        job = SG.Job(); job.app = self.app
        self.assertEqual(job.tick(), [])                      # not due yet
        it = SG.get(self.app, sid); it["at"] = (SG.utcnow() - datetime.timedelta(minutes=30)).isoformat(); SG._save(self.app, it)
        done = job.tick()                                     # missed while the editor was down: applied now
        self.assertEqual(done[0]["status"], "applied")
        self.assertIn("minutes after its time", SG.get(self.app, sid)["history"][-1]["what"])
        self.assertEqual(STATE["writes"], 1)

    def test_past_time_refused(self):
        st, obj = self.stage("at", (SG.utcnow() - datetime.timedelta(hours=1)).isoformat())
        self.assertEqual(st, 400)

    def test_client_lane_has_no_date(self):
        at = (SG.utcnow() + datetime.timedelta(hours=1)).isoformat()
        st, obj = self.stage("at", at, applies="next_client_update")
        self.assertEqual(obj["staged"]["status"], "draft")

    def test_cancel_and_queue(self):
        sid = self.stage("queue")[1]["staged"]["id"]
        self.assertEqual(SG.get(self.app, sid)["status"], "queued")
        SG.cancel(self.app, sid)
        with self.assertRaises(C.Bad):
            SG.apply(self.app, sid)

    def test_backstop_stops_a_direct_database_write(self):
        st, obj = C.dispatch(self.app, "POST", "zzstagetest/rawsql", {}, {"_stage": {"when": "draft"}})
        self.assertEqual(st, 202)
        self.assertEqual(STATE["writes"], 0)
        self.assertEqual(obj["staged"]["kind"], "db")

    def test_backstop_off_outside_staging(self):
        st, obj = C.dispatch(self.app, "POST", "zzstagetest/rawsql", {}, {})
        self.assertEqual((st, STATE["writes"]), (200, 1))

    def test_actions_refused_while_staging(self):
        st, obj = C.dispatch(self.app, "POST", "zzstagetest/restart", {}, {"_stage": {"when": "draft"}})
        self.assertEqual(st, 403)

    def test_sql_write_detection(self):
        self.assertFalse(C._sql_writes("SELECT updated_at, 'delete' AS w FROM x"))
        self.assertTrue(C._sql_writes("select 1;\ninsert into x values (1)"))
        self.assertTrue(C._sql_writes("  DO $$ BEGIN END $$;"))

    def test_monster_reload_only_claims_families_the_server_reloaded(self):
        calls = []
        def fake(method, port, path, body=None, timeout=2.0):
            calls.append(path)
            if path == "/admin/capabilities":
                return 200, {"monsterReload": {"version": 1, "families": ["attributes", "loot"]}}
            return 200, {"ok": True, "revision": "r9", "families": ["attributes"]}
        orig, C._http, C.mgmt_port = C._http, fake, (lambda app: 9090)
        try:
            item = {"id": "x", "tables": ["monster_loot_rules"]}
            self.assertIn("not loot", SG._monster_reload(self.app, item))
            item = {"id": "x", "tables": ["gm_monster_attributes"]}
            self.assertIn("live now", SG._monster_reload(self.app, item))
            item = {"id": "x", "tables": ["gm_monster_spawns"]}
            self.assertIn("cannot reload spawns", SG._monster_reload(self.app, item))
        finally:
            C._http = orig

    def test_monster_content_flag(self):
        obj = self.stage()[1]["staged"]
        self.assertTrue(obj["monster_content"])


if __name__ == "__main__":
    unittest.main()
