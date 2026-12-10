"""Monster workbench E3: hand edits are marked spawn-edit rows, never touch another writer's rows or hide a step switch."""
import sys
import unittest
from pathlib import Path
from unittest import mock
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from modules import _hand_edits as H
from modules.common import Bad


def spawn(obj, src="published", step=False, name="Grey wolf"):
    exp = {"physical_attack": {"kind": "step", "text": "W23 attack step"}} if step else {}
    return {"object": obj, "source": src, "name": name, "explicit": exp}


class Values(unittest.TestCase):
    def test_clean(self):
        self.assertEqual({"maximum_health": 5000, "hit": None}, H.clean_values({"hp": "5000", "hit": None}))
        for bad in ({}, {"hp": None}, {"hp": 0}, {"hit": -1}, {"level": 5}, {"hp": "x"}, {"hp": 2 ** 31}, []):
            with self.assertRaises(Bad):
                H.clean_values(bad)

    def test_objects(self):
        self.assertEqual([3, 5], H._objects([5, "3", 5]))
        for bad in ([], None, ["a"], [-1], list(range(H.MAX_SPAWNS + 1))):
            with self.assertRaises(Bad):
                H._objects(bad)


class Rules(unittest.TestCase):
    def run_check(self, rows, spawns, cols, reset=False, objects=(1, 2)):
        with mock.patch.object(H.W, "_q", return_value=rows):
            return H.check(None, 31, list(objects), spawns, cols, reset=reset)

    def test_foreign_rows_and_gm_spawns_are_refused(self):
        with self.assertRaisesRegex(Bad, "own values, set by an HP change of 21 Nov"):
            self.run_check([{"object_id": 1, "updated_by": "b21-s1"}], [spawn(1), spawn(2)], {"maximum_health": 9})
        with self.assertRaisesRegex(Bad, "added on GM monsters"):
            self.run_check([], [spawn(1, "gm"), spawn(2)], {"maximum_health": 9})
        with self.assertRaisesRegex(Bad, "not on this map"):
            self.run_check([], [spawn(1)], {"maximum_health": 9})

    def test_gm_spawns_take_stats_but_not_hp(self):
        self.assertEqual([], self.run_check([], [spawn(1, "gm"), spawn(2)], {"physical_attack": 500, "maximum_health": None}))

    def test_attack_on_a_step_type_is_refused_but_hp_is_fine(self):
        with self.assertRaisesRegex(Bad, "hide that switch"):
            self.run_check([], [spawn(1, step=True), spawn(2, step=True)], {"physical_attack": 500})
        self.assertEqual([], self.run_check([], [spawn(1, step=True), spawn(2, step=True)], {"maximum_health": 500, "physical_attack": None}))

    def test_own_rows_are_returned(self):
        rows = [{"object_id": 1, "updated_by": "hand:admin", "maximum_health": 10}]
        self.assertEqual(rows, self.run_check(rows, [spawn(1), spawn(2)], {"hit": 5}))
        self.assertEqual("after_restart", H.applies({"hit": 5}, rows), "resetting an HP hand edit needs the restart too")
        self.assertEqual("hot_reload", H.applies({"hit": 5}, []))


class Sql(unittest.TestCase):
    def test_upsert_only_over_hand_rows_and_reset_only_deletes_them(self):
        s = H.statements(31, [7], {"maximum_health": 900}, "admin", "")
        self.assertIn("ON CONFLICT (map_id, object_id) DO UPDATE", s[0])
        self.assertIn("WHERE gm_monster_spawn_edits.updated_by LIKE 'hand:%'", s[0])
        self.assertIn("'hand:admin'", s[0])
        self.assertIn("900, NULL", s[0])
        r = H.reset_statements(31, [7, 8])
        self.assertEqual(["DELETE FROM public.gm_monster_spawn_edits WHERE map_id = 31 AND object_id = ANY(ARRAY[7,8]::bigint[]) "
                          "AND updated_by LIKE 'hand:%'"], r)


class SuggestedAttack(unittest.TestCase):
    def test_suggested_attack_locks_attack_like_a_step(self):
        s = {"object": 1, "source": "published", "name": "Boa", "explicit": {"physical_attack": {"kind": "suggested", "text": "the suggested attack"}}}
        with mock.patch.object(H.W, "_q", return_value=[]):
            with self.assertRaisesRegex(Bad, "the suggested attack"):
                H.check(None, 31, [1], [s], {"physical_attack": 9})
            self.assertEqual([], H.check(None, 31, [1], [s], {"hit": 9}))

    def test_passive_monsters_take_no_attack(self):
        s = {"object": 1, "source": "published", "name": "Spartan Spy", "passive": True, "explicit": {}}
        with mock.patch.object(H.W, "_q", return_value=[]):
            with self.assertRaisesRegex(Bad, "passive monster"):
                H.check(None, 31, [1], [s], {"magic_attack": 9})
            self.assertEqual([], H.check(None, 31, [1], [s], {"hit": 9}))


if __name__ == "__main__":
    unittest.main()
