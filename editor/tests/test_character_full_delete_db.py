"""NODELETE (the admin 26 Nov): Delete ONE deleted character permanently + Restore, against an explicit COPY of the database.

  GODSWAR_FULL_DELETE_PSQL="psql -h 127.0.0.1 -p 55496" GODSWAR_FULL_DELETE_DB=godswar_nodelete \
  GODSWAR_CHAR_DELETE_ID=8 PGGSSENCMODE=disable python3 -m unittest tests.test_character_full_delete_db

GODSWAR_CHAR_DELETE_ID is a character that is ALREADY deleted (lifecycle_state 'deleted') on that copy. Checks: an active
character is refused; a wrong confirmation is refused; the delete removes every row of that character (cascade, evidence,
reviewed number columns) and nothing of the account or its other characters; the backup is listed under Deleted
completely as a character; Restore brings every table of public + signup back byte for byte (md5 of every table), still
deleted; restoring again is refused. Every table is fingerprinted before and after, so a stray change anywhere fails."""
import os
import shlex
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from modules import common, character, _account_purge as AP  # noqa: E402,F401
from reborn import Reborn  # noqa: E402

PSQL = os.environ.get("GODSWAR_FULL_DELETE_PSQL")
DB = os.environ.get("GODSWAR_FULL_DELETE_DB")
CID = os.environ.get("GODSWAR_CHAR_DELETE_ID")
# the editor's own (non-superuser) login for the routes, e.g. "psql -h 127.0.0.1 -p 55496 -U gweditor": proves the
# documented grants (w23-account-delete-grants.sql + nodelete-grants.sql) are enough. Fixtures and fingerprints use PSQL.
EDPSQL = os.environ.get("GODSWAR_FULL_DELETE_EDITOR_PSQL")


@unittest.skipUnless(PSQL and DB and CID, "needs GODSWAR_FULL_DELETE_PSQL / _DB and GODSWAR_CHAR_DELETE_ID (a private copy)")
class CharacterFullDelete(unittest.TestCase):
    def test_editor_login_is_not_superuser(self):
        if not EDPSQL:
            self.skipTest("GODSWAR_FULL_DELETE_EDITOR_PSQL not given")
        self.assertFalse(Reborn(EDPSQL, DB, writable=False, live=False, backup_dir=None).pg.json(
            "(SELECT to_jsonb(rolsuper) FROM pg_roles WHERE rolname = current_user)"))

    def setUp(self):
        t = shlex.split(PSQL)
        if DB in ("godswar", "godswar_release") or "-p" not in t or int(t[t.index("-p") + 1]) < 10000:
            raise ValueError("use a private copy on a loopback port >= 10000, never live")
        self.tmp = tempfile.TemporaryDirectory()
        self.rb = Reborn(PSQL, DB, writable=True, live=False, backup_dir=self.tmp.name)
        self.ed = Reborn(EDPSQL, DB, writable=True, live=False, backup_dir=self.tmp.name) if EDPSQL else self.rb
        self.changes = []
        self.app = SimpleNamespace(reborn=self.ed, changes=self.changes, record_reborn_change=self.changes.append,
                                   a=SimpleNamespace(rates_mgmt=None), rates=None)
        common.CATALOG.rb = self.ed

    def tearDown(self):
        self.tmp.cleanup()

    def call(self, method, route, body=None):
        return common.dispatch(self.app, method, "character/" + route, {}, body, {})

    def fingerprint(self):
        tables = self.rb.pg.json("(SELECT jsonb_agg(n.nspname || '.' || c.relname ORDER BY 1) FROM pg_class c JOIN pg_namespace n "
                                 "ON n.oid = c.relnamespace WHERE n.nspname IN ('public', 'signup') AND c.relkind IN ('r', 'p'))")
        out = {}
        for i in range(0, len(tables), 40):
            part = tables[i:i + 40]
            out.update(self.rb.pg.json("jsonb_build_object(%s)" % ", ".join(
                "%s, (SELECT count(*) || '|' || coalesce(md5(string_agg(x::text, '~' ORDER BY x::text)), '-') FROM %s x)" % (
                    common.lit(t), AP.qsql(t)) for t in part)))
        return out

    def leftovers(self, aid, cid, pids):
        covered, _k, _u = AP.classify(self.rb.pg.json(AP.columns_sql()))
        nulled = {"public.pet_operation_audit", "public.login_window_award_claims", "public.character_marriages"}
        covered = [c for c in covered if c["by"] != "account" and c["qt"] not in nulled]      # SET NULL tables keep rows
        hits = {}
        for t, cond in AP.id_conditions(covered, aid, [cid], pids).items():
            n = self.rb.pg.json("(SELECT to_jsonb(count(*)) FROM %s WHERE %s)" % (AP.qsql(t), cond))
            if n:
                hits[t] = n
        if self.rb.pg.json("(SELECT to_jsonb(count(*)) FROM character_base WHERE id = %d)" % cid):
            hits["public.character_base"] = 1
        return hits

    def test_round_trip(self):
        cid = int(CID)
        ch = self.rb.pg.json("(SELECT json_build_object('id', id, 'account_id', account_id, 'name', name, 'state', lifecycle_state) "
                             "FROM character_base WHERE id = %d)" % cid)
        self.assertEqual(ch["state"], "deleted", "GODSWAR_CHAR_DELETE_ID must be a deleted character")
        aid = ch["account_id"]
        others = self.rb.pg.json("(SELECT coalesce(jsonb_agg(id ORDER BY id), '[]') FROM character_base WHERE account_id = %d AND id <> %d)"
                                 % (aid, cid))
        pids = self.rb.pg.json("(SELECT coalesce(jsonb_agg(id), '[]') FROM character_pets WHERE user_id = %d)" % cid)
        # an active character of the same account (when there is one) is refused: only a deleted one can go for good
        if others:
            act = self.rb.pg.json("(SELECT to_jsonb(id) FROM character_base WHERE id IN (%s) AND lifecycle_state = 'active' LIMIT 1)"
                                  % ",".join(map(str, others)))
            if act:
                st, p = self.call("GET", "lifecycle/%d/full-delete-plan" % act)
                self.assertEqual(st, 200, p)
                self.assertFalse(p["can_delete"])
                self.assertTrue(any("is not deleted" in b for b in p["blockers"]), p["blockers"])
        st, p = self.call("GET", "lifecycle/%d/full-delete-plan" % cid)
        self.assertEqual(st, 200, p)
        self.assertTrue(p["can_delete"], p["blockers"])
        self.assertEqual(p["account"]["id"], aid)
        self.assertIn("public.character_base", {t["table"] for t in p["tables"]})
        self.assertNotIn("public.accounts", {t["table"] for t in p["tables"]})
        # ON DELETE SET NULL keys: a pet audit row (and a per-ACCOUNT login award claim when an award exists) keep their
        # row with the link cleared, as the database would; Restore puts the link back
        self.rb.pg.run("INSERT INTO pet_operation_audit (request_id, user_id, user_id_snapshot, operation, outcome, reason_code) "
                       "VALUES (gen_random_uuid(), %d, %d, 'summon', 'rejected', 'nodelete-test');" % (cid, cid))
        audit_id = self.rb.pg.json("(SELECT to_jsonb(max(id)) FROM pet_operation_audit WHERE reason_code = 'nodelete-test')")
        made_award = False
        if not self.rb.pg.json("(SELECT to_jsonb(count(*)) FROM login_window_awards)"):
            self.rb.pg.run("INSERT INTO login_window_awards (name, starts_at, ends_at, per_scope, enabled, created_by) VALUES "
                           "('nodelete-test', now() - interval '2 days', now() - interval '1 day', 'account', false, 'nodelete-test');")
            made_award = True
        award = self.rb.pg.json("(SELECT to_jsonb(min(id)) FROM login_window_awards)")
        if award:
            self.rb.pg.run("INSERT INTO login_window_award_claims (award_id, claim_key, account_id, character_id, delivered_to) "
                           "VALUES (%d, 'a:%d', %d, %d, 'bag') ON CONFLICT DO NOTHING;" % (award, aid, aid, cid))
        st, p = self.call("GET", "lifecycle/%d/full-delete-plan" % cid)
        self.assertIn("public.pet_operation_audit", {x["table"] for x in p["set_null"]}, p["set_null"])
        before = self.fingerprint()
        st, r = self.call("POST", "lifecycle/%d/full-delete" % cid, {"confirm": ch["name"] + "x"})
        self.assertEqual(st, 400, r)
        self.assertEqual(self.fingerprint(), before, "a refused delete changes nothing")
        st, r = self.call("POST", "lifecycle/%d/full-delete" % cid, {"confirm": ch["name"]})
        self.assertEqual(st, 200, r)
        self.assertEqual(self.leftovers(aid, cid, pids), {})
        self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(coalesce(user_id, -1)) FROM pet_operation_audit WHERE id = %d)" % audit_id), -1,
                         "the pet audit row stays with its link cleared (ON DELETE SET NULL)")
        if award:
            self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(count(*)) FROM login_window_award_claims WHERE award_id = %d AND "
                                             "claim_key = 'a:%d' AND character_id IS NULL)" % (award, aid)), 1,
                             "the per-account login award stays claimed for the account")
        mid = self.fingerprint()
        changed = {t for t in before if before[t] != mid.get(t)}
        self.assertNotIn("public.accounts", changed, "the account row is untouched")
        self.assertEqual(self.rb.pg.json("(SELECT coalesce(jsonb_agg(id ORDER BY id), '[]') FROM character_base WHERE account_id = %d)"
                                         % aid), others, "the account's other characters stay")
        self.assertTrue(self.changes and "DELETE PERMANENTLY" in self.changes[-1]["action"], "audited in the change log")
        st, ls = self.call("GET", "full-deletes")
        top = ls["backups"][0]
        self.assertEqual((top["file"], top["kind"], top["character_id"], top["restored"], top["account_exists"]),
                         (r["backup"], AP.KIND_CHAR, cid, False, True))
        st, x = self.call("POST", "full-deletes/restore", {"file": "../" + r["backup"]})
        self.assertEqual(st, 400, x)
        st, x = self.call("POST", "full-deletes/restore", {"file": r["backup"]})
        self.assertEqual(st, 200, x)
        after = self.fingerprint()
        self.assertEqual({t: (before[t], after.get(t)) for t in before if before[t] != after.get(t)}, {})
        self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(lifecycle_state) FROM character_base WHERE id = %d)" % cid), "deleted")
        st, x = self.call("POST", "full-deletes/restore", {"file": r["backup"]})
        self.assertEqual(st, 403, x)                                         # the character exists again
        # a kept row removed after the permanent delete (e.g. by another account's delete) must not block the restore
        st, r2 = self.call("POST", "lifecycle/%d/full-delete" % cid, {"confirm": ch["name"]})
        self.assertEqual(st, 200, r2)
        self.rb.pg.run("DELETE FROM pet_operation_audit WHERE id = %d;" % audit_id)
        st, x = self.call("POST", "full-deletes/restore", {"file": r2["backup"]})
        self.assertEqual(st, 200, x)
        self.assertTrue(any("pet_operation_audit" in g for g in x["links_not_restored"]), x)
        self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(lifecycle_state) FROM character_base WHERE id = %d)" % cid), "deleted")
        if award:
            self.rb.pg.run("DELETE FROM login_window_award_claims WHERE award_id = %d AND claim_key = 'a:%d';" % (award, aid))
        if made_award:
            self.rb.pg.run("DELETE FROM login_window_awards WHERE name = 'nodelete-test';")


    def test_guild_gone_before_restore(self):
        """A deleted character still in a guild is deleted permanently; the guild is disbanded; Restore brings the
        character back without that membership (reported), never with a row pointing at a guild that is gone."""
        cid = int(CID)
        ch = self.rb.pg.json("(SELECT json_build_object('name', name, 'state', lifecycle_state) FROM character_base WHERE id = %d)" % cid)
        self.assertEqual(ch["state"], "deleted")
        lord = self.rb.pg.json("(SELECT to_jsonb(min(id)) FROM character_base WHERE id <> %d AND lifecycle_state = 'active' "
                               "AND id NOT IN (SELECT lord_character_id FROM guilds) AND id NOT IN (SELECT character_id FROM guild_members))" % cid)
        gid = self.rb.pg.json("(SELECT to_jsonb(coalesce(max(id), 0) + 1000) FROM guilds)")
        self.rb.pg.run("UPDATE character_base SET consortia = %d, consortia_job = 6, guild_duty = 6, consortia_contribute = 5 "
                       "WHERE id = %d;" % (0, cid))
        self.rb.pg.run("DELETE FROM guild_members WHERE character_id = %d;"
                       "INSERT INTO guilds (id, name, lord_character_id, created_at, updated_at) OVERRIDING SYSTEM VALUE VALUES (%d, 'NdGone', %d, now(), now());"
                       "INSERT INTO guild_members (character_id, guild_id, duty, joined_at) VALUES (%d, %d, 1, now()), (%d, %d, 6, now());"
                       % (cid, gid, lord, lord, gid, cid, gid))
        self.rb.pg.run("UPDATE character_base SET consortia = %d WHERE id = %d;" % (gid, cid))
        st, r = self.call("POST", "lifecycle/%d/full-delete" % cid, {"confirm": ch["name"]})
        self.assertEqual(st, 200, r)
        self.assertIn("public.guild_members", {t["table"] for t in r["tables"]})
        self.rb.pg.run("DELETE FROM guilds WHERE id = %d;" % gid)          # disbanded meanwhile (members cascade)
        st, x = self.call("POST", "full-deletes/restore", {"file": r["backup"]})
        self.assertEqual(st, 200, x)
        self.assertTrue(any("guild_members" in d for d in x["rows_left_out"]), x)
        self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(count(*)) FROM guild_members WHERE character_id = %d)" % cid), 0)
        self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(count(*)) FROM guild_members m WHERE NOT EXISTS "
                                         "(SELECT 1 FROM guilds g WHERE g.id = m.guild_id))"), 0, "no member row without its guild")
        self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(lifecycle_state) FROM character_base WHERE id = %d)" % cid), "deleted")
        self.assertEqual(self.rb.pg.json("(SELECT jsonb_build_array(consortia, consortia_job, guild_duty, consortia_contribute) "
                                         "FROM character_base WHERE id = %d)" % cid), [0, 0, 0, 0],
                         "the character comes back guildless (RemoveMember's reset)")

    def test_old_guild_gone_current_guild_kept(self):
        """Altar offerings to an OLD guild that is disbanded later are left out on Restore, but the character's CURRENT
        guild (consortia + guild_members, still there) is kept as it was."""
        cid = int(CID)
        ch = self.rb.pg.json("(SELECT json_build_object('name', name, 'state', lifecycle_state) FROM character_base WHERE id = %d)" % cid)
        self.assertEqual(ch["state"], "deleted")
        free = self.rb.pg.json("(SELECT coalesce(jsonb_agg(id ORDER BY id), '[]') FROM (SELECT id FROM character_base WHERE id <> %d "
                               "AND lifecycle_state = 'active' AND id NOT IN (SELECT lord_character_id FROM guilds) "
                               "AND id NOT IN (SELECT character_id FROM guild_members) ORDER BY id LIMIT 2) q)" % cid)
        self.assertEqual(len(free), 2, "needs two free active characters as guild lords")
        old, cur = [self.rb.pg.json("(SELECT to_jsonb(coalesce(max(id), 0) + %d) FROM guilds)" % k) for k in (2000, 3000)]
        self.rb.pg.run("DELETE FROM guild_members WHERE character_id = %d; DELETE FROM guild_altar_worship WHERE character_id = %d;"
                       "INSERT INTO guilds (id, name, lord_character_id, created_at, updated_at) OVERRIDING SYSTEM VALUE VALUES "
                       "(%d, 'NdOld', %d, now(), now()), (%d, 'NdCur', %d, now(), now());"
                       "INSERT INTO guild_members (character_id, guild_id, duty, joined_at) VALUES (%d, %d, 1, now()), (%d, %d, 1, now()), "
                       "(%d, %d, 6, now());"
                       "INSERT INTO guild_altar_worship (guild_id, character_id, building_type, points, updated_at, settled_at) VALUES "
                       "(%d, %d, 0, 7, now(), now());"
                       "UPDATE character_base SET consortia = %d, consortia_job = 6, guild_duty = 6, consortia_contribute = 3 WHERE id = %d;"
                       % (cid, cid, old, free[0], cur, free[1], free[0], old, free[1], cur, cid, cur, old, cid, cur, cid))
        st, r = self.call("POST", "lifecycle/%d/full-delete" % cid, {"confirm": ch["name"]})
        self.assertEqual(st, 200, r)
        self.rb.pg.run("DELETE FROM guilds WHERE id = %d;" % old)          # the OLD guild is disbanded meanwhile
        st, x = self.call("POST", "full-deletes/restore", {"file": r["backup"]})
        self.assertEqual(st, 200, x)
        self.assertTrue(any("guild_altar_worship" in d for d in x["rows_left_out"]), x)
        self.assertFalse(any("guild columns cleared" in d for d in x["rows_left_out"]), x)
        self.assertEqual(self.rb.pg.json("(SELECT jsonb_build_array(consortia, guild_duty, consortia_contribute) FROM character_base "
                                         "WHERE id = %d)" % cid), [cur, 6, 3], "its current guild is untouched")
        self.assertEqual(self.rb.pg.json("(SELECT to_jsonb(count(*)) FROM guild_members WHERE character_id = %d AND guild_id = %d)"
                                         % (cid, cur)), 1)
        self.rb.pg.run("DELETE FROM guild_members WHERE guild_id = %d; DELETE FROM guilds WHERE id = %d;"
                       "UPDATE character_base SET consortia = 0, consortia_job = 0, guild_duty = 0, consortia_contribute = 0 WHERE id = %d;"
                       % (cur, cur, cid))

if __name__ == "__main__":
    unittest.main()
