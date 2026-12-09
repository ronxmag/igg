#!/usr/bin/env python3
"""Public drop list (/drops): the export (odds wording, what is hidden, season lines, icon cut) and the site route
(off unless GWSIGNUP_DROPS_DIR is set). No database, no network.

    PYTHONPATH=<jinja2 + markupsafe> python3 test/drops/test_drops_unit.py
"""
import io
import json
import os
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
SIGNUP = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.join(SIGNUP, "tools"))
sys.path.insert(0, os.path.join(SIGNUP, "test", "mail"))
sys.path.insert(0, os.path.join(SIGNUP, "app"))
import export_drops as X  # noqa: E402

HIDE_NONE = X.load_hidden(None)


def index():
    return {
        "monsters": [
            {"key": "A_normal_wolf_001", "name": "Plain Wolf", "per_map": {"11": [31, 35], "14": [40]}},
            {"key": "A_elite_mage_010", "name": "[Elite]Hakaar", "per_map": {"5": [60]}},
            {"key": "A_normal_ghost_001", "name": "Ghost", "per_map": {}, "maps": [3]},          # never spawns
            {"key": "A_normal_gm_001", "name": "GM Dummy", "per_map": {"99": [1]}},             # GM/test map
            {"key": "A_normal_bat_001", "name": "Bat", "per_map": {"11": [20]}},
        ],
        "maps": {"11": {"name": "Marathon", "section": "regular"}, "14": {"name": "Nemea Forest", "section": "regular"},
                 "5": {"name": "Thebes", "section": "regular"}, "3": {"name": "Somewhere", "section": "regular"},
                 "99": {"name": "GM Island", "section": "other"}},
        "specials": [{"key": "halloween", "name": "Pumpkin Candy and Warrior Soul", "who": "everyone", "season": "Halloween",
                      "items": [4507, 3943]},
                     {"key": "golden_gem", "name": "Golden Gem", "who": "world_bosses_own_map", "items": [4259]}],
        "rates": {"drop.chance": 1.25},
    }


def row(item, key, mp, bp, src="table", note="", rank="normal", name=None, lv=(31, 35), qty="1", rarity="plain"):
    return {"item": item, "src": src, "key": key, "name": name or key, "map": mp, "lvmin": lv[0], "lvmax": lv[1],
            "rank": rank, "bp": bp, "qty": qty, "note": note, "rarity": rarity}


ITEMS = {"1000": {"name": "Short Sword", "sprite": 107, "category": "One-Hand Sword", "playlv": 1},
         "4507": {"name": "Pumpkin Candy", "sprite": 5, "category": "EXP potion"},
         "4259": {"name": "Golden Gem", "sprite": 6, "category": "Forge material"}}


class Odds(unittest.TestCase):
    def test_words(self):
        self.assertEqual(X.odds_text(10000), "every kill")
        self.assertEqual(X.odds_text(10000, "3"), "every kill (3)")
        self.assertEqual(X.odds_text(7500), "75% of kills")
        self.assertEqual(X.odds_text(5000), "50% of kills")
        self.assertEqual(X.odds_text(9990), "99% of kills", "not certain, so never 100%")
        self.assertEqual(X.odds_text(2500), "about 1 in 4 kills")
        self.assertEqual(X.odds_text(1500), "about 1 in 6.7 kills")
        self.assertEqual(X.odds_text(125), "about 1 in 80 kills")
        self.assertEqual(X.odds_text(75), "about 1 in 130 kills")
        self.assertEqual(X.odds_text(1), "about 1 in 10,000 kills")
        self.assertEqual(X.odds_text(0), "never")

    def test_names(self):
        self.assertEqual(X.clean_name("[Elite]Hakaar"), "Hakaar")
        self.assertEqual(X.clean_name("[E]Komors"), "Komors")
        self.assertEqual(X.clean_name("[BOSS]Darkmist"), "Darkmist")
        self.assertEqual(X.clean_name("Plain Wolf"), "Plain Wolf")


class Collapse(unittest.TestCase):
    def build(self, rows, hidden=HIDE_NONE):
        return X.build_payload(index(), rows, ITEMS, hidden, when="test")

    def test_spawned_only_and_sections(self):
        p = self.build([row(1000, "A_normal_wolf_001", 11, 125), row(1000, "A_normal_wolf_001", 14, 125),
                        row(1000, "A_normal_ghost_001", 3, 500), row(1000, "A_normal_gm_001", 99, 500),
                        row(1000, "A_normal_bat_001", 11, 0)])
        self.assertEqual(len(p["lines"]), 1, p["lines"])
        ln = p["lines"][0]
        self.assertEqual((ln["m"], ln["mp"], ln["o"]), ("A_normal_wolf_001", [11, 14], "about 1 in 80 kills"))
        self.assertNotIn("99", p["maps"])
        self.assertNotIn("A_normal_ghost_001", p["monsters"])

    def test_hide_list(self):
        rows = [row(1000, "A_normal_wolf_001", 11, 125), row(1000, "A_elite_mage_010", 5, 300, rank="elite", lv=(60, 60))]
        for hidden, left in (({"monsters": ["A_elite_mage_010"]}, ["A_normal_wolf_001"]), ({"maps": ["11"]}, ["A_elite_mage_010"]),
                             ({"items": ["1000"]}, []), ({"sections": ["regular"]}, [])):
            h = {k: set(v) for k, v in HIDE_NONE.items()}
            h.update({k: {str(x) for x in v} for k, v in hidden.items()})
            self.assertEqual(sorted(ln["m"] for ln in self.build(rows, h)["lines"]), left, hidden)

    def test_hidden_file(self):
        with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False) as f:
            json.dump({"maps": [11], "items": [4507]}, f)
        try:
            h = X.load_hidden(f.name)
        finally:
            os.unlink(f.name)
        self.assertEqual(h["maps"], {"11"})
        self.assertEqual(h["sections"], {"other", "arena"}, "the GM/test and arena sections stay hidden by default")

    def test_season_collapses_to_one_line(self):
        note = "Pumpkin Candy and Warrior Soul: Any monster while Halloween is open; each item on its own roll. (Halloween only)"
        rows = [row(4507, k, m, 400, src="season", note=note) for k, m in
                (("A_normal_wolf_001", 11), ("A_normal_wolf_001", 14), ("A_elite_mage_010", 5), ("A_normal_bat_001", 11))]
        p = self.build(rows)
        self.assertEqual(len(p["lines"]), 1)
        ln = p["lines"][0]
        self.assertEqual((ln["m"], ln["a"], ln["w"], ln["mp"]), ("@everyone", "Any monster", "Halloween", []))
        note2 = "Key Pieces: Any monster on Marathon or Peloponnese while the anniversary is open. (Anniversary only)"
        idx = index()
        idx["specials"].append({"key": "anniversary", "name": "Key Pieces", "who": "maps_11_13", "season": "Anniversary", "items": [3995]})
        p2 = X.build_payload(idx, [row(3995, "A_normal_wolf_001", 11, 100, src="season", note=note2)], ITEMS, HIDE_NONE, when="t")
        self.assertEqual((p2["lines"][0]["mp"], sorted(p2["maps"])), ([11, 13], ["11", "13"]), "area maps come from the export")
        self.assertEqual(p["monsters"], {}, "an area line names no monster")

    def test_hidden_special_and_fields(self):
        h = {k: set(v) for k, v in HIDE_NONE.items()}
        h["specials"] = {"golden_gem"}
        note = "Golden Gem: Open-map world bosses, killed on their own map."
        self.assertEqual(self.build([row(4259, "A_elite_mage_010", 5, 125, src="special", note=note)], h)["lines"], [])
        p = self.build([row(1000, "A_elite_mage_010", 5, 125, rank="elite", note="area table for this map; secret")])
        self.assertEqual(set(p["lines"][0]), {"i", "m", "bp", "o", "q", "ra", "mp", "l"}, "only whitelisted fields")
        self.assertEqual(p["monsters"]["A_elite_mage_010"], {"n": "Hakaar", "r": "elite", "s": "other"})

    def test_medusa_and_window(self):
        rows = [row(1000, "medusa:boss-euryale", None, 1500, src="medusa", name="Euryale (Normal)", rank="boss", lv=(130, 130)),
                row(1000, "A_normal_wolf_001", 11, 125, note="only during Spring Fair")]
        p = self.build(rows)
        med = next(ln for ln in p["lines"] if ln["m"].startswith("medusa:"))
        self.assertEqual((med["x"], med["mp"], med["o"]), ("Medusa Island", [], "about 1 in 6.7 kills"))
        two = self.build([row(1000, "medusa:boss-medusa", None, 1000, src="medusa", name="Medusa (Normal)", rank="boss",
                              note="Medusa Island, Normal difficulty", lv=(130, 130)),
                          row(1000, "medusa:boss-medusa", None, 500, src="medusa", name="Medusa (Mythic)", rank="boss",
                              note="Medusa Island, Mythic difficulty", lv=(150, 150))])
        self.assertEqual(sorted(m["n"] for m in two["monsters"].values()), ["Medusa (Mythic)", "Medusa (Normal)"],
                         "each difficulty is its own monster")
        self.assertEqual(sorted(ln["bp"] for ln in two["lines"]), [500, 1000])
        p3 = self.build([row(1000, "medusa:elite-astrologer-a-006", None, 900, src="medusa", name="Astrologer (Normal)", lv=(120, 120))])
        self.assertEqual(p3["monsters"]["medusa:elite-astrologer-a-006:?"]["r"], "elite", "Medusa elites keep their rank")
        self.assertEqual(next(ln for ln in p["lines"] if ln["m"] == "A_normal_wolf_001")["w"], "Spring Fair")


class ShowMaps(unittest.TestCase):
    def test_show_override(self):
        h = {k: set(v) for k, v in HIDE_NONE.items()}
        h["show_maps"] = {"99": {"name": "Aether Sanctum", "section": "regular"}}
        p = X.build_payload(index(), [row(1000, "A_normal_gm_001", 99, 500)], ITEMS, h, when="t")
        self.assertEqual((len(p["lines"]), p["maps"]["99"]["n"]), (1, "Aether Sanctum"))


class Names(unittest.TestCase):
    def test_item_templates_fill_catalogue_gaps(self):
        idx = index()
        idx["item_templates"] = {"4900": ["Valour Laurel", "consume item", None]}
        p = X.build_payload(idx, [row(4900, "A_normal_wolf_001", 11, 125)], ITEMS, HIDE_NONE, when="t")
        self.assertEqual((p["items"]["4900"]["n"], p["items"]["4900"]["c"]), ("Valour Laurel", "Consumable"))


class Icons(unittest.TestCase):
    def test_cut_round_trip(self):
        d = tempfile.mkdtemp()
        w, h = X.PER_ROW * X.TILE, 2 * X.TILE
        rows = []
        for y in range(h):
            line = bytearray()
            for x in range(w):
                tile = (y // X.TILE) * X.PER_ROW + x // X.TILE
                line += bytes((tile % 256, x % 256, y % 256, 255))
            rows.append(line)
        src = os.path.join(d, "atlas.png")
        X._png_write(src, w, h, rows)
        out = os.path.join(d, "cut.png")
        remap = X.cut_icons(src, [70, 3, 3, None], out)
        self.assertEqual(remap, {3: 0, 70: 1})
        cw, ch, crows = X._png_read(out)
        self.assertEqual((cw, ch), (X.OUT_PER_ROW * X.TILE, X.TILE))
        self.assertEqual(crows[0][0], 3)                                   # tile 3 first
        self.assertEqual(crows[5][X.TILE * 4], 70)                         # tile 70 second
        self.assertEqual(crows[5][X.TILE * 4 + 1], (70 % X.PER_ROW) * X.TILE % 256)
        try:
            from PIL import Image                                          # cross-check with a real decoder when present
            with Image.open(out) as im:
                self.assertEqual(im.size, (cw, ch))
        except ImportError:
            pass


class Route(unittest.TestCase):
    def call(self, app, path):
        got = {}

        def start(status, headers, exc=None):
            got["status"], got["headers"] = status, dict(headers)
        body = b"".join(app({"REQUEST_METHOD": "GET", "PATH_INFO": path, "wsgi.input": io.BytesIO(b"")}, start))
        return got["status"], got["headers"], body

    def app(self, **env):
        import test_mail_unit as t
        return t.make_app(key=t.KEY, TEMPLATE_DIR=os.path.join(SIGNUP, "templates"), STATIC_DIR=os.path.join(SIGNUP, "static"), **env)[0]

    def test_off_by_default(self):
        a = self.app()
        for p in ("/drops", "/drops/data.js", "/drops/icons.png"):
            self.assertTrue(self.call(a, p)[0].startswith("404"), p)

    def test_on_with_folder(self):
        d = tempfile.mkdtemp()
        self.assertTrue(self.call(self.app(DROPS_DIR=d), "/drops")[0].startswith("404"), "no data file yet: still off")
        with open(os.path.join(d, "drops-data.js"), "w") as f:
            f.write("window.GW_DROPS = {};\n")
        a = self.app(DROPS_DIR=d)
        s, h, b = self.call(a, "/drops")
        self.assertTrue(s.startswith("200"))
        self.assertIn(b'src="/drops/data.js"', b)
        self.assertIn(b'src="/static/drops.js', b)
        self.assertNotIn(b"style=", b, "no inline styles (CSP)")
        s, h, b = self.call(a, "/drops/data.js")
        self.assertTrue(s.startswith("200"))
        self.assertTrue(h["Content-Type"].startswith("text/javascript"))
        got = {}
        body = a({"REQUEST_METHOD": "GET", "PATH_INFO": "/drops/data.js", "HTTP_IF_NONE_MATCH": h["ETag"],
                  "wsgi.input": io.BytesIO(b"")}, lambda st, hd, exc=None: got.update(st=st))
        self.assertEqual((got["st"], b"".join(body)), ("304 Not Modified", b""), "unchanged file: 304")
        weak = 'W/' + h["ETag"][:-1] + '-gzip"'
        a({"REQUEST_METHOD": "GET", "PATH_INFO": "/drops/data.js", "HTTP_IF_NONE_MATCH": weak, "wsgi.input": io.BytesIO(b"")},
          lambda st, hd, exc=None: got.update(st=st))
        self.assertEqual(got["st"], "304 Not Modified", "Caddy's weak, suffixed ETag still matches")
        self.assertTrue(self.call(a, "/drops/icons.png")[0].startswith("404"), "missing icons file: 404")
        self.assertTrue(self.call(a, "/drops/../gwsignup.env")[0].startswith("404"))

    def test_links_only_while_on(self):
        """The guides, side menu and footer link to /drops only while the page is on (no dead links when off)."""
        off = self.app()
        self.assertNotIn(b'href="/drops"', self.call(off, "/guides")[2])
        self.assertNotIn(b'href="/drops"', self.call(off, "/guides/classes")[2])
        d = tempfile.mkdtemp()
        with open(os.path.join(d, "drops-data.js"), "w") as f:
            f.write("window.GW_DROPS = {};\n")
        on = self.app(DROPS_DIR=d)
        self.assertGreaterEqual(self.call(on, "/guides")[2].count(b'href="/drops"'), 3, "guides tile, side menu, footer")
        self.assertIn(b'href="/drops"', self.call(on, "/download")[2], "footer on every page")

    def test_unchanged_export_keeps_files(self):
        d = tempfile.mkdtemp()
        payload = X.build_payload(index(), [row(1000, "A_normal_wolf_001", 11, 125)], ITEMS, HIDE_NONE, when="first")
        self.assertGreater(X.write(d, json.loads(json.dumps(payload)), None), 0)
        before = os.stat(os.path.join(d, "drops-data.js")).st_mtime_ns
        again = X.build_payload(index(), [row(1000, "A_normal_wolf_001", 11, 125)], ITEMS, HIDE_NONE, when="second")
        self.assertEqual(X.write(d, again, None), 0, "same list: nothing rewritten")
        self.assertEqual(os.stat(os.path.join(d, "drops-data.js")).st_mtime_ns, before)
        changed = X.build_payload(index(), [row(1000, "A_normal_wolf_001", 11, 250)], ITEMS, HIDE_NONE, when="third")
        self.assertGreater(X.write(d, changed, None), 0, "a changed chance is written")
        with open(os.path.join(d, "drops-data.js"), encoding="utf-8") as f:
            self.assertIn('"generated":"third"', f.read())


if __name__ == "__main__":
    unittest.main(verbosity=1)
