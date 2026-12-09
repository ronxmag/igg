"""Mail page (modules/mail.py): text cleaning like the game's MailRules.Clean, the SQL for search / send / delete, the
message when the letters table is missing, and who may use the page.
Run: cd editor/tests && python3 -m unittest test_mail_unit"""
import http.client
import sys
import threading
import types
import unittest
from http.server import ThreadingHTTPServer
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from modules import common, mail as ML  # noqa: E402

READY = {"table": True, "read": True, "write": True, "blocks": True}
LETTER = {"id": 7, "sender_name": "Ann", "recipient": "Bob", "recipient_id": 3, "deleted_at": None, "deleted_by": None,
          "created_at": "2026-12-05T04:00:00+00:00", "expires_at": "2027-01-04T04:00:00+00:00", "read_at": None, "body": "hi"}


class Ctx:
    def __init__(self, body=None, query=None, writable=True):
        self.body = body or {}
        self.query = query or {}
        self.app = SimpleNamespace()
        self.rb = SimpleNamespace(writable=writable, db="test")

    def need_rb(self):
        return self.rb

    def q(self, key, default=""):
        return self.query.get(key, default)


class Base(unittest.TestCase):
    ready = READY

    def setUp(self):
        self.sql = []
        self.writes = []
        self.letter = dict(LETTER)
        self.attachments = []

        def fake_q(ctx, sql):
            self.sql.append(sql)
            if sql.startswith("json_build_object('table'"):
                return self.ready
            if "FROM public.character_base c WHERE lower(c.name)" in sql:
                return {"id": 3, "name": "Bob", "inbox": 4} if "lower('bob')" in sql else None
            if "'in_post'" in sql:
                return self.attachments
            if "'body', m.body" in sql:
                return self.letter if "WHERE m.id = 7)" in sql else None
            if "'total'" in sql:
                return {"total": 1, "rows": [dict(LETTER)]}
            if "server_rates" in sql:
                return 1
            if "GROUP BY m.sender_name" in sql:
                return [{"sender_name": "Ann", "kind": "player", "letters": 12, "recipients": 9}]
            if "'shown', count(*)" in sql:
                return {"shown": 1, "all": 2, "week": 2}
            raise AssertionError("unexpected query: " + sql)
        patch.object(ML.W, "_q", side_effect=fake_q).start()
        patch.object(ML.W, "_write", side_effect=lambda ctx, scopes, what, stmts, fields, **kw:
                     self.writes.append((scopes, what, stmts, fields, kw)) or {"ok": True, "change": {"id": "rw-1"}}).start()
        patch.object(common, "scope", side_effect=lambda table, where, pk=None, **kw: {"table": table, "where": where, "pk": pk}).start()

    def tearDown(self):
        patch.stopall()


class Cleaning(unittest.TestCase):
    def test_same_rule_as_the_server(self):
        self.assertEqual(ML.clean("Hello | world", 40), "Hello   world")
        self.assertEqual(ML.clean("a\tb\nc\r\nd", 40), "a b c  d")
        self.assertEqual(ML.clean("café 你好!", 40), "caf    !")
        self.assertEqual(ML.clean("  pad  ", 40), "pad")
        self.assertEqual(ML.clean(None, 40), "")
        self.assertEqual(ML.clean("~ and space are kept ~", 40), "~ and space are kept ~")
        # cut first, then trimmed: a cut that ends in spaces loses them (MailRules.Clean breaks at maxLength, then Trim)
        self.assertEqual(ML.clean("abc   defg", 5), "abc")
        self.assertEqual(len(ML.clean("x" * 500, ML.BODY_MAX)), 400)
        self.assertEqual(ML.clean("|||", 40), "")

    def test_check_send_cleans_and_requires(self):
        s = ML.check_send({"to": " Bob ", "sender_name": "", "subject": "Hi|there", "body": "Line 1\nLine 2"})
        self.assertEqual(s, {"to": "Bob", "sender_name": "GM", "subject": "Hi there", "body": "Line 1 Line 2"})
        self.assertEqual(ML.check_send({"to": "Bob", "sender_name": "x" * 50, "subject": "s", "body": "b"})["sender_name"], "x" * 32)
        self.assertEqual(ML.check_send({"to": "Bob", "sender_name": "你", "subject": "s", "body": "b"})["sender_name"], "GM")
        for bad in ({"to": "", "subject": "s", "body": "b"}, {"to": "Bob", "subject": "|||", "body": "b"},
                    {"to": "Bob", "subject": "s", "body": "\n\t"}, {"to": "Bob", "subject": 5, "body": "b"},
                    {"to": "x" * 33, "subject": "s", "body": "b"}, {"to": "Bob", "subject": "s", "body": "b" * 5000}, None):
            with self.subTest(bad=bad), self.assertRaises(common.Bad):
                ML.check_send(bad)


class Sql(unittest.TestCase):
    def test_send_sql(self):
        s = ML.send_sql(3, "GM", "It's here", "Text")
        self.assertTrue(s.startswith("INSERT INTO public.mail_letters (recipient_character_id, sender_character_id, sender_name, kind"))
        self.assertIn("VALUES (3, NULL, 'GM', 'gm', 'It''s here', 'Text', 0, transaction_timestamp() + make_interval(years => 100))", s)

    def test_delete_sql_only_touches_live_rows_and_sets_both_columns(self):
        guard, upd = ML.delete_sql(9)
        self.assertIn("RAISE EXCEPTION 'gwadmin-conflict:", guard)
        self.assertIn("id = 9 AND deleted_at IS NULL", guard)
        self.assertEqual(upd, "UPDATE public.mail_letters SET deleted_at = now(), deleted_by = 'gm' WHERE id = 9 AND deleted_at IS NULL")

    def test_search_sql(self):
        s = ML.search_sql("O'Neil_%", "any", False, 2)
        self.assertIn("strpos(lower(coalesce(m.sender_name, '')), lower('O''Neil_%')) > 0", s)
        self.assertIn("strpos(lower(coalesce(r.name, '')), lower('O''Neil_%')) > 0", s)
        self.assertNotIn("LIKE", s.upper().replace("ILIKE", "LIKE").replace("'O''NEIL_%'", ""))
        self.assertIn("m.deleted_at IS NULL AND m.expires_at > now()", s)
        self.assertIn("ORDER BY m.id DESC LIMIT 50 OFFSET 50", s)
        to = ML.search_sql("bob", "to", True, 1)
        self.assertNotIn("m.sender_name, ''", to)
        self.assertNotIn("AND m.deleted_at IS NULL AND m.expires_at > now()", to)
        self.assertIn("AND m.deleted_at IS NULL AND m.expires_at > now()", ML.search_sql("bob", "to", False, 1))
        self.assertNotIn("WHERE", ML.search_sql("", "any", True, 1).split("'rows'")[0].split("count(*)")[1])
        with self.assertRaises(common.Bad):
            ML.search_sql("x", "cc", False, 1)

    def test_recipient_lookup_is_case_insensitive_and_live_names_only(self):
        s = ML.recipient_sql("BoB")
        self.assertIn("lower(c.name) = lower('BoB')", s)
        self.assertIn("c.lifecycle_state = 'active' AND (to_jsonb(c) ->> 'name_released_at') IS NULL", s)

    def test_top_senders(self):
        s = ML.top_senders_sql()
        self.assertIn("make_interval(days => 7)", s)
        self.assertIn("GROUP BY m.sender_name, m.kind", s)


class Routes(Base):
    def test_send_writes_one_gm_letter(self):
        out = ML.send(Ctx({"to": "bob", "subject": "Welcome", "body": "Hello|there"}))
        scopes, what, stmts, fields, kw = self.writes[-1]
        self.assertEqual(fields, ["mail_letters.*"])
        self.assertEqual(scopes[0]["where"], "recipient_character_id = 3 AND kind = 'gm'")
        self.assertEqual(stmts, [ML.send_sql(3, "GM", "Welcome", "Hello there")])
        self.assertEqual(kw["applies"], "now")
        self.assertEqual((out["recipient"]["name"], out["inbox"], out["full"]), ("Bob", 5, False))
        self.assertIn("next /mail", out["note"])

    def test_send_refuses_unknown_or_deleted_character(self):
        with self.assertRaises(common.NotFound):
            ML.send(Ctx({"to": "Ghost", "subject": "s", "body": "b"}))
        self.assertEqual(self.writes, [])

    def test_delete(self):
        out = ML.delete(Ctx(), "7")
        scopes, what, stmts, fields, kw = self.writes[-1]
        self.assertEqual(scopes[0]["where"], "id = 7")
        self.assertEqual(stmts, ML.delete_sql(7))
        self.assertEqual(out["letter_id"], 7)
        with self.assertRaises(common.NotFound):
            ML.delete(Ctx(), "8")
        self.letter["deleted_at"], self.letter["deleted_by"] = "2026-12-05T05:00:00+00:00", "player"
        with self.assertRaises(common.Bad):
            ML.delete(Ctx(), "7")
        self.assertEqual(len(self.writes), 1)

    def test_search_and_letter_in_brisbane_time(self):
        r = ML.search(Ctx(query={"name": "Bob", "who": "to", "all": "1", "page": "1"}))
        self.assertEqual((r["total"], r["who"], r["all"]), (1, "to", True))
        self.assertEqual(r["rows"][0]["created"], "2026-12-05 14:00")
        self.assertEqual(ML.letter(Ctx(), "7")["expires"], "2027-01-04 14:00")
        with self.assertRaises(common.NotFound):
            ML.letter(Ctx(), "8")

    def test_overview(self):
        o = ML.overview(Ctx())
        self.assertTrue(o["ready"] and o["writable"] and o["switch"])
        self.assertEqual(o["top"][0]["letters"], 12)
        self.assertEqual(o["limits"]["subject"], 40)


class Parcels(Base):
    """Step C: silver and items per letter, read-only, with collected / waiting / returned."""
    ready = dict(READY, parcels=True)
    WAIT_ITEM = {"id": 1, "kind": "mail_item", "item_id": 2001, "quantity": 1, "character_id": 3, "holder": "Bob",
                 "claimed_at": None, "source": "mail:7", "note": None, "in_post": True}

    def test_ready_sql_checks_the_step_c_columns_and_rights(self):
        s = ML.ready_sql()
        self.assertIn("'parcels'", s)
        for col in ("silver", "returned_at", "mail_letter_id", "item_instance_id"):
            self.assertIn("'%s'" % col, s)
        self.assertIn(") = 4 AND", s)
        self.assertIn("to_regclass('public.character_items')", s)

    def test_sql(self):
        a = ML.attachments_sql(7)
        self.assertIn("(e.mail_letter_id = 7 OR e.source = 'mail-return:' || 7::text)", a)
        self.assertIn("coalesce(i.item_location = 5, false)", a)
        self.assertNotIn("'post'", ML.search_sql("", "any", True, 1))
        self.assertIn("'post', (SELECT json_build_object(", ML.search_sql("", "any", True, 1, parcels=True))
        self.assertIn("e.mail_letter_id = m.id OR e.source = 'mail-return:' || m.id::text", ML.letter_sql(7, True))
        self.assertNotIn("'silver', m.silver", ML.letter_sql(7))
        for sql in (a, ML.search_sql("", "any", True, 1, parcels=True)):
            self.assertNotIn("%", sql.replace("%s", ""))   # no stray format or LIKE wildcards

    def test_post_state(self):
        self.assertEqual(ML.post_state({}), "")
        self.assertEqual(ML.post_state(None, silver=500), "missing")
        self.assertEqual(ML.post_state({"items": 2, "silver_rows": 1, "waiting": 3}), "waiting")
        self.assertEqual(ML.post_state({"items": 1, "silver_rows": 1, "collected": 2}), "collected")
        self.assertEqual(ML.post_state({"items": 2, "waiting": 1, "collected": 1}), "part collected")
        self.assertEqual(ML.post_state({"items": 1, "waiting": 1, "returned": 1}), "returned, waiting")
        self.assertEqual(ML.post_state({"items": 1, "collected": 1}, returned_at="2026-12-05T00:00:00+00:00"), "returned, collected")
        self.assertEqual(ML.post_state({"items": 1, "closed": 1}), "closed")
        self.assertEqual(ML.post_state({"items": 1, "waiting": 1}, silver=500), "waiting, silver row missing")

    def test_attachment_state(self):
        w = dict(self.WAIT_ITEM)
        self.assertEqual(ML.attachment_state(w), "waiting in Bob's Prize Chest (item in the post)")
        self.assertEqual(ML.attachment_state(dict(w, in_post=False)), "waiting in Bob's Prize Chest (item no longer in the post)")
        got = dict(w, claimed_at="2026-12-05T05:00:00+00:00")
        self.assertEqual(ML.attachment_state(got), "collected by Bob, 2026-12-05 15:00")
        back = dict(w, source="mail-return:7", holder="Ann")
        self.assertEqual(ML.attachment_state(back), "returned: waiting in Ann's Prize Chest (item in the post)")
        self.assertEqual(ML.attachment_state(dict(back, claimed_at="2026-12-05T05:00:00+00:00")),
                         "returned and collected by the sender, 2026-12-05 15:00")
        closed = dict(got, note="x [closed: the item was no longer in the post]")
        self.assertTrue(ML.attachment_state(closed).startswith("closed:"))
        self.assertEqual(ML.attachment_state({"kind": "silver", "character_id": 3, "holder": None, "claimed_at": None}),
                         "waiting in #3's Prize Chest")

    def test_letter_route_lists_what_it_carried(self):
        self.letter.update(silver=1500, returned_at=None, post={"items": 1, "silver_rows": 0, "waiting": 1})
        self.attachments = [dict(self.WAIT_ITEM, quantity=3)]
        out = ML.letter(Ctx(), "7")
        self.assertTrue(out["parcels"])
        whats = [(a["what"], a["state"]) for a in out["attachments"]]
        self.assertEqual(whats[0], ("Item 2001 x3", "waiting in Bob's Prize Chest (item in the post)"))   # no catalogue in tests
        self.assertEqual(whats[1][0], "1,500 Silver")
        self.assertIn("no Prize Chest row found", whats[1][1])
        self.assertEqual(out["post_state"], "waiting, silver row missing")
        self.assertEqual(self.writes, [])

    def test_names_come_from_the_catalogue(self):
        ctx = Ctx()
        ctx.catalog = SimpleNamespace(name=lambda typ, i: "Bronze Sword" if (typ, i) == ("item", 2001) else None)
        rows = ML.describe_attachments(ctx, [self.WAIT_ITEM, {"kind": "silver", "quantity": 1000, "character_id": 3,
                                                             "holder": "Bob", "claimed_at": "2026-12-05T05:00:00+00:00"}], 1000)
        self.assertEqual([r["what"] for r in rows], ["Bronze Sword", "1,000 Silver"])
        self.assertEqual(rows[1]["state"], "collected by Bob, 2026-12-05 15:00")

    def test_search_rows_carry_the_post(self):
        r = ML.search(Ctx())
        self.assertTrue(r["parcels"])
        self.assertTrue(any("'post', (SELECT" in q for q in self.sql))


class MissingTable(Base):
    ready = {"table": False, "read": False, "write": False, "blocks": False}

    def test_page_says_so_instead_of_failing(self):
        o = ML.overview(Ctx())
        self.assertFalse(o["ready"])
        self.assertIn("no letters table yet", o["reason"])
        self.assertNotIn("top", o)
        for call in (lambda: ML.search(Ctx()), lambda: ML.letter(Ctx(), "7"), lambda: ML.delete(Ctx(), "7"),
                     lambda: ML.send(Ctx({"to": "bob", "subject": "s", "body": "b"}))):
            with self.assertRaises(common.Refused) as e:
                call()
            self.assertIn("no letters table yet", str(e.exception))
        self.assertEqual(self.writes, [])


class NoGrants(Base):
    ready = {"table": True, "read": True, "write": False, "blocks": True}

    def test_read_only_role_can_search_but_not_write(self):
        o = ML.overview(Ctx())
        self.assertTrue(o["ready"])
        self.assertFalse(o["writable"])
        ML.search(Ctx())
        for call in (lambda: ML.delete(Ctx(), "7"), lambda: ML.send(Ctx({"to": "bob", "subject": "s", "body": "b"}))):
            with self.assertRaises(common.Refused):
                call()
        self.assertEqual(self.writes, [])


class ReadOnlyEditor(unittest.TestCase):
    """An editor started read-only (not --live, not a copy) refuses both writes before any SQL is sent."""
    def test_world_write_guard_refuses(self):
        ctx = Ctx({"to": "bob", "subject": "s", "body": "b"}, writable=False)
        ctx.rows_write = lambda *a, **k: self.fail("rows_write must not run")
        with self.assertRaises(common.Refused):
            ML.W._write(ctx, [], "x", ["SELECT 1"], ["mail_letters.*"])

    def test_write_rule_exists(self):
        r = common.GLOSSARY.rules("mail_letters")
        self.assertEqual(r.get("editor"), "edit")
        common.check_fields(["mail_letters.*"])   # no 403


def _gwadmin():
    try:
        from smoke import find_gwadmin_dir
        return find_gwadmin_dir()
    except Exception:      # noqa: BLE001
        return None


@unittest.skipUnless(_gwadmin(), "gwadmin.py not found: set GWADMIN_TOOLS to the folder of GodsWar-VPS/tools/gwadmin.py")
class SignedOutIsRefused(unittest.TestCase):
    """The page is for signed-in editor administrators (GM accounts with editor_admin) like every other page."""
    def setUp(self):
        sys.path.insert(0, _gwadmin())
        from editor_auth import Auth
        from server import Handler
        self.auth = Auth(lambda **kw: None, lambda: 100.0)
        app = types.SimpleNamespace(auth=self.auth, bootstrap_token="x" * 48, csrf="csrf",
                                    a=types.SimpleNamespace(verbose=False, public_origin="https://editor.example"))

        class TestHandler(Handler):
            pass
        TestHandler.app = app
        self.httpd = ThreadingHTTPServer(("127.0.0.1", 0), TestHandler)
        self.thread = threading.Thread(target=self.httpd.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.httpd.shutdown()
        self.httpd.server_close()
        self.thread.join()

    def request(self, method, path, body=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.httpd.server_port)
        conn.request(method, path, body, {"Host": "127.0.0.1", "Content-Type": "application/json"})
        r = conn.getresponse()
        r.read()
        conn.close()
        return r.status

    def test_every_mail_route_needs_a_session(self):
        for path in ("/api/m/mail/overview", "/api/m/mail/search?name=a", "/api/m/mail/letter/1"):
            self.assertEqual(self.request("GET", path), 401, path)
        for path in ("/api/m/mail/send", "/api/m/mail/letter/1/delete"):
            self.assertEqual(self.request("POST", path, '{"to":"a","subject":"s","body":"b"}'), 401, path)


if __name__ == "__main__":
    unittest.main()
