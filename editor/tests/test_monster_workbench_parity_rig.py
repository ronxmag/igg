"""Monster workbench parity (rig only): the editor's numbers for every spawn equal the game server's, curve for curve.

Needs a rig database with curves and the server's dump of the same database:
  ProtocolChecks --monster-curve-parity "<connection>" <dump.jsonl>
  MONSTER_PARITY_DB=godswar_curves MONSTER_PARITY_DUMP=<dump.jsonl> python3 -m unittest tests/test_monster_workbench_parity_rig.py
Skipped without those (a unit run has no database). Read-only."""
import json
import os
import subprocess
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from modules import curves as C

DB, DUMP = os.environ.get("MONSTER_PARITY_DB"), os.environ.get("MONSTER_PARITY_DUMP")
PSQL = os.environ.get("MONSTER_PARITY_PSQL", "/opt/homebrew/opt/postgresql@17/bin/psql -h 127.0.0.1 -p 55496 -U admin").split()


def pg_json(sql):
    env = dict(os.environ, PGGSSENCMODE="disable")
    out = subprocess.run(PSQL + ["-d", DB, "-X", "-A", "-t", "-v", "ON_ERROR_STOP=1", "-c", "SELECT to_jsonb(%s)" % sql],
                         capture_output=True, text=True, env=env)
    if out.returncode:
        raise RuntimeError(out.stderr.strip())
    return json.loads(out.stdout) if out.stdout.strip() else None


@unittest.skipUnless(DB and DUMP, "rig only: set MONSTER_PARITY_DB and MONSTER_PARITY_DUMP")
class Parity(unittest.TestCase):
    def test_every_spawn_equals_the_server(self):
        ctx = SimpleNamespace(rb=SimpleNamespace(pg=SimpleNamespace(json=pg_json)), catalog=SimpleNamespace(name=lambda k, key: None))
        ctx.need_rb = lambda: ctx.rb
        server = {}
        for line in open(DUMP, encoding="utf-8"):
            r = json.loads(line)
            server[(r["map"], r["object"])] = r
        maps = sorted({m for m, _ in server})
        compared, diffs = 0, []
        for mid in maps:
            if C.kind_of(mid) != "spawns":
                continue
            curves = C._curve_dict(C._curve_rows(ctx, mid))
            for s in C.load_spawns(ctx, mid):
                want = server.get((mid, s["object"]))
                if not want:
                    continue      # a spawn the map entry would skip (validation, grid, NPC id) or a disabled one
                hp, prof = C.effective_spawn(mid, s, curves)
                got = dict(prof, hp=hp)
                compared += 1
                for k in ("hp", "physical_attack", "magic_attack", "physical_defense", "magic_defense", "hit", "dodge", "critical",
                          "critical_resistance"):
                    if got[k] != want[k]:
                        diffs.append("map %d object %d %s %s: editor %s, server %s" % (mid, s["object"], s["template"], k, got[k], want[k]))
        print("compared %d spawns on %d maps, %d differences" % (compared, len(maps), len(diffs)))
        self.assertGreater(compared, 5000)
        self.assertEqual([], diffs[:30])


if __name__ == "__main__":
    unittest.main()
