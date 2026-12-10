"""Unit tests for modules/_hub_spawns.py (Map hub: fill an area, move / edit many spawns). No database: the DB helpers
are replaced, like tests/test_world_*_unit.py do.

    python3 -m pytest editor/tests/test_hub_spawns_unit.py
"""
import os
import sys
import unittest
from types import SimpleNamespace

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from modules import common, world as W  # noqa: E402
from modules import _hub_spawns as HS  # noqa: E402
from modules import _world_gm as G  # noqa: E402

PKT = bytearray(120)
PKT[12:16] = (40).to_bytes(4, "little")      # level
PKT[24:28] = (5000).to_bytes(4, "little")    # max HP
HEX = bytes(PKT).hex()


def plane_with_wall(x_from):
    """a walk map that is blocked for every x >= x_from (2048 x 2048 cells of 0.25)."""
    p = bytearray(2048 * 2048)
    col = int((x_from + 256) * 4)
    for row in range(2048):
        p[row * 2048 + col: (row + 1) * 2048] = b"\x01" * (2048 - col)
    return bytes(p)


class FillPoints(unittest.TestCase):
    BOX = (0.0, 0.0, 100.0, 50.0)

    def test_count_inside_box_and_spaced(self):
        pts, info = HS.fill_points(self.BOX, count=40, gap=4, seed=7)
        self.assertEqual(len(pts), 40)
        self.assertEqual(info["placed"], 40)
        for x, z in pts:
            self.assertTrue(0 <= x <= 100 and 0 <= z <= 50)
        for i, a in enumerate(pts):
            for b in pts[i + 1:]:
                self.assertGreaterEqual((a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2, 16 - 1e-6)

    def test_same_inputs_same_points(self):
        a, _ = HS.fill_points(self.BOX, count=25, gap=3, seed=99)
        b, _ = HS.fill_points(self.BOX, count=25, gap=3, seed=99)
        c, _ = HS.fill_points(self.BOX, count=25, gap=3, seed=100)
        self.assertEqual(a, b)
        self.assertNotEqual(a, c)

    def test_spacing_mode_fills_what_fits(self):
        pts, _ = HS.fill_points(self.BOX, spacing=10, gap=3, seed=1)
        self.assertEqual(len(pts), 50)             # 10 x 5 cells

    def test_walls_skipped(self):
        plane = plane_with_wall(50)
        pts, info = HS.fill_points(self.BOX, spacing=10, gap=3, plane=plane, seed=1)
        self.assertTrue(pts)
        self.assertTrue(all(x < 50 for x, _ in pts))
        self.assertGreater(info["walls"], 0)

    def test_keeps_clear_of_existing(self):
        avoid = [(50.0, 25.0)]
        pts, info = HS.fill_points(self.BOX, count=30, gap=8, avoid=avoid, seed=3)
        self.assertTrue(all((x - 50) ** 2 + (z - 25) ** 2 >= 64 for x, z in pts))

    def test_limit(self):
        pts, _ = HS.fill_points((-200.0, -200.0, 200.0, 200.0), spacing=1, gap=1, seed=1, limit=HS.FILL_MAX)
        self.assertEqual(len(pts), HS.FILL_MAX)


class Refusals(unittest.TestCase):
    def setUp(self):
        self.ctx = SimpleNamespace()
        self._mn = W._map_name
        W._map_name = lambda ctx, mid: "Athens"

    def tearDown(self):
        W._map_name = self._mn

    def test_cap(self):
        room = {"gm_total": 19990, "gm_left": 10, "free_ids": 4000}
        msg = HS._too_many(self.ctx, 1, 11, room)
        self.assertIn("20,000", msg)
        self.assertIn("only 10 more", msg)
        self.assertIsNone(HS._too_many(self.ctx, 1, 10, room))

    def test_object_ids(self):
        msg = HS._too_many(self.ctx, 1, 6, {"gm_total": 0, "gm_left": 20000, "free_ids": 5})
        self.assertIn("room for 5 more", msg)

    def test_box(self):
        with self.assertRaises(common.Bad):
            HS._box([0, 0, 0.5, 10])
        with self.assertRaises(common.Bad):
            HS._box([0, 0, 300, 10])
        self.assertEqual(HS._box([10, 20, 0, 5]), (0.0, 5.0, 10.0, 20.0))


class Batch(unittest.TestCase):
    def sel(self):
        return [{"object_id": 101, "template_key": "deer", "gm": False, "x": 10.0, "z": 10.0, "edit": None},
                {"object_id": 46001, "template_key": "deer", "gm": True, "id": 7, "x": 20.0, "z": 20.0, "facing": 1.25,
                 "row": {"hex": HEX, "enabled": False}}]

    def test_plan_only_asked_columns(self):
        edits, gms, problems = HS.plan_batch(self.sel(), 5, -5, None, 9000, None)
        self.assertEqual(problems, [])
        self.assertEqual(edits, [{"object_id": 101, "pos_x": 15.0, "pos_z": 5.0, "maximum_health": 9000, "current_health": 9000}])
        g = gms[0]
        self.assertEqual((g["x"], g["z"], g["enabled"], g["max_hp"], g["level"], g["facing"]), (25.0, 15.0, False, 9000, None, 1.25))

    def test_off_map_and_walls_refused(self):
        _, _, problems = HS.plan_batch(self.sel(), 250, 0, None, None, None)
        self.assertTrue(any("off the map" in p for p in problems))
        plane = plane_with_wall(12)
        _, _, problems = HS.plan_batch(self.sel(), 5, 0, None, None, None, plane)
        self.assertTrue(any("unwalkable" in p for p in problems))
        _, _, problems = HS.plan_batch(self.sel(), 5, 0, None, None, None, plane, allow_walls=True)
        self.assertEqual(problems, [])

    def test_edit_sql_keeps_other_columns(self):
        sql = HS._edit_sql(1, [{"object_id": 101, "level": 50}, {"object_id": 102, "level": 50}, {"object_id": 103, "enabled": False}])
        self.assertEqual(len(sql), 2)
        lv = next(s for s in sql if "level" in s)
        self.assertIn("(1, 101, 50, 'gwadmin-web')", lv)
        self.assertIn("DO UPDATE SET level = EXCLUDED.level, updated_by = EXCLUDED.updated_by", lv)
        self.assertNotIn("maximum_health", lv)
        self.assertNotIn("pos_x", lv)

    def test_gm_packet_keeps_facing(self):
        import struct
        g = HS.plan_batch(self.sel(), 1, 1, 60, None, True)[1][0]
        pkt = bytes.fromhex(G._packet(g["hex"], g["object_id"], g["x"], g["z"], g["facing"], g["level"], g["max_hp"])[2:])
        self.assertEqual(struct.unpack_from("<I", pkt, W.P_LEVEL)[0], 60)
        self.assertEqual(struct.unpack_from("<I", pkt, W.P_MAX_HP)[0], 5000)
        self.assertAlmostEqual(struct.unpack_from("<f", pkt, W.P_FACING)[0], 1.25, places=5)
        self.assertAlmostEqual(struct.unpack_from("<f", pkt, W.P_X)[0], 21.0, places=4)
        self.assertEqual(struct.unpack_from("<I", pkt, W.P_OBJECT)[0], 46001)


class BatchRoute(unittest.TestCase):
    """the route: one write, version guard first, scope covers every touched row."""

    def setUp(self):
        self.saved = (G.gm_map, W._q, W._write, HS._plane_for, W._map_name)
        G.gm_map = lambda ctx, mid: {"published": [{"object_id": 101, "template_key": "deer", "x": 10, "z": 10}],
                                     "edits": [], "gm_spawns": [{"id": 7, "object_id": 46001, "template_key": "deer",
                                                                 "pos_x": 20, "pos_z": 20, "facing": 0.5}],
                                     "version": "a" * 32}
        W._q = lambda ctx, sql: [{"id": 7, "hex": HEX, "enabled": True}]
        HS._plane_for = lambda ctx, mid: None
        W._map_name = lambda ctx, mid: "Athens"
        self.calls = []
        W._write = lambda ctx, sc, act, stmts, fields, **kw: self.calls.append((sc, act, stmts, kw)) or {"ok": True}

    def tearDown(self):
        G.gm_map, W._q, W._write, HS._plane_for, W._map_name = self.saved

    def test_one_write(self):
        ctx = SimpleNamespace(body={"map_id": 1, "version": "a" * 32, "object_ids": [101, 46001], "move": {"dx": 2, "dz": 0},
                                    "set": {"level": 30}})
        r = HS.batch(ctx)
        self.assertEqual((r["changed"], r["game"], r["gm"]), (2, 1, 1))
        self.assertEqual(len(self.calls), 1)
        sc, act, stmts, kw = self.calls[0]
        self.assertIn("gwadmin-conflict", stmts[1])
        self.assertEqual({s["table"] for s in sc}, {"gm_monster_spawn_edits", "gm_monster_spawns"})
        self.assertIn("101, 46001", sc[0]["where"])
        self.assertEqual(kw["guard"], ["gm_monsters"])
        self.assertIn("moved +2.0, +0.0, level 30", act)

    def test_gone_spawn_refused(self):
        ctx = SimpleNamespace(body={"map_id": 1, "version": "a" * 32, "object_ids": [101, 999], "set": {"enabled": False}})
        with self.assertRaises(common.Bad):
            HS.batch(ctx)

    def test_nothing_to_do(self):
        ctx = SimpleNamespace(body={"map_id": 1, "version": "a" * 32, "object_ids": [101]})
        with self.assertRaises(common.Bad):
            HS.batch(ctx)


class Transporters(unittest.TestCase):
    DOC = {"npcs": [{"key": "Tele_A", "map": 1, "x": 10, "z": 20, "transporter": True},
                    {"key": "Shop_A", "map": 1, "x": 0, "z": 0, "transporter": False},
                    {"key": "Tele_B", "map": 2, "x": 5, "z": 5, "transporter": True}],
           "teleports": [{"npc": "Tele_A", "sub": 1, "target_map": 2, "x": 1, "z": 2, "level": 10},
                         {"npc": "Tele_A", "sub": 2, "target_map": 9, "x": 3, "z": 4, "level": 30},
                         {"npc": "Tele_B", "sub": 1, "target_map": 1, "x": 0, "z": 0, "level": 1}]}

    def setUp(self):
        self.saved = (common.mgmt_port, common._http, W._map_name)
        W._map_name = lambda ctx, mid: "map %d" % mid
        self.ctx = SimpleNamespace(app=None, catalog=SimpleNamespace(name=lambda t, k: None))

    def tearDown(self):
        common.mgmt_port, common._http, W._map_name = self.saved

    def test_not_connected(self):
        common.mgmt_port = lambda app: None
        self.assertIn("unavailable", HS._layer_transporters(self.ctx, 1, {}))

    def test_server_down(self):
        common.mgmt_port = lambda app: 9090

        def boom(*a, **k):
            raise OSError("refused")
        common._http = boom
        self.assertIn("did not answer", HS._layer_transporters(self.ctx, 1, {})["unavailable"])

    def test_this_map_only(self):
        common.mgmt_port = lambda app: 9090
        seen = {}
        common._http = lambda m, port, path, timeout=None: seen.update(timeout=timeout) or (200, self.DOC)
        r = HS._layer_transporters(self.ctx, 1, {})
        self.assertEqual(seen["timeout"], 2.0)
        self.assertEqual([n["key"] for n in r["npcs"]], ["Tele_A"])
        self.assertEqual([(t["sub"], t["target_name"], t["level"]) for t in r["npcs"][0]["teleports"]],
                         [(1, "map 2", 10), (2, "map 9", 30)])


if __name__ == "__main__":
    unittest.main()
