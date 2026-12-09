"""Monster workbench E2: the test character's options, talents, compact request and saved builds (no server needed)."""
import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from modules import _test_build as TB
from modules.common import Bad


class Options(unittest.TestCase):
    def test_defaults_limits_and_pick(self):
        o = TB.options({})
        self.assertEqual((0, 150, 10, 12, "best"), (o["profession"], o["level"], o["quality"], o["grade"], o["pick"]))
        self.assertEqual("defence", TB.options({"pick": "defence"})["pick"])
        self.assertEqual("best", TB.options({"pick": "anything"})["pick"])
        for bad in ({"level": 0}, {"quality": 21}, {"stats": 6}, {"stones": 5}, {"profession": 4}, {"spread": [1]}):
            with self.assertRaises(Bad):
                TB.options(bad)
        o = TB.options({"spread": {"slots": {"3": {"stats": 2}}, "talents": {"7": 5}}})
        self.assertEqual({3: {"stats": 2}}, o["spread"]["slots"])
        self.assertEqual({7: 5}, o["spread"]["talents"])

    def test_presets_match_w23(self):
        w = TB.PRESETS["w23"]
        self.assertEqual((5, 1, 0, 0, 0, "defence"), (w["quality"], w["grade"], w["stats"], w["stones"], w["talent_rank"], w["pick"]))


class Talents(unittest.TestCase):
    def test_prerequisite_needs_rank(self):
        t = [{"id": 1, "prefix": 0}, {"id": 2, "prefix": 1, "prefix_rank": 5}, {"id": 3, "prefix": 2, "prefix_rank": 1}]
        self.assertEqual([[1, 5], [2, 5], [3, 5]], TB.talent_ranks(t, 5, {}))
        self.assertEqual([[1, 3]], TB.talent_ranks(t, 3, {}), "rank 3 < the 5 talent 2 needs; talent 3 follows")
        self.assertEqual([[1, 5], [2, 1]], TB.talent_ranks(t, 5, {3: 0, 2: 1}))
        self.assertEqual([], TB.talent_ranks(t, 0, {}))


class Request(unittest.TestCase):
    def test_compact_keeps_positional_nulls_and_drops_dict_nulls(self):
        self.assertEqual({"a": [1, None, {"b": 2}]}, TB._compact({"a": [1, None, {"b": 2, "c": None}], "d": None}))

    def test_a_mystic_body_fits_the_first_read(self):
        rows = [{"slot_index": s, "prop_id": 21000 + s, "item_quality": 10, "item_grade": 12, "holy_socket_count": 2,
                 **{"attribute%d" % n: 100 + n for n in range(1, 5)}, **{"attribute_level%d" % n: 12 for n in range(1, 5)},
                 **{"holy_socket%d_effect_id" % n: 30 + n for n in (1, 2)}, **{"holy_socket%d_level" % n: 10 for n in (1, 2)},
                 **{"holy_socket%d_value" % n: 250 for n in (1, 2)}} for s in range(12)]
        cols = sorted({k for r in rows for k in r}, key=lambda k: (k != "slot_index", k))
        body = {"actor": "web:curves:test-build", "character": "Some_base_name", "mode": "build", "profession": 2, "level": 200,
                "talents": [[i, 60] for i in range(1000, 1040)], "equipment_columns": cols, "equipment": [[r.get(c) for c in cols] for r in rows]}
        self.assertLess(len(json.dumps(TB._compact(body), separators=(",", ":"))), 3800)


class Saved(unittest.TestCase):
    def test_save_list_delete(self):
        with tempfile.TemporaryDirectory() as d:
            ctx = SimpleNamespace(app=SimpleNamespace(changes_dir=str(Path(d) / "changes")))
            self.assertEqual(["Lv150 test"], [x["name"] for x in TB.save(ctx, "Lv150 test", {"level": 150})])
            with self.assertRaises(Bad):
                TB.save(ctx, "../x", {})
            self.assertEqual([], TB.delete(ctx, "Lv150 test"))


if __name__ == "__main__":
    unittest.main()
