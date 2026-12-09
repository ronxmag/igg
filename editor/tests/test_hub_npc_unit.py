#!/usr/bin/env python3
"""The Map hub's NPC part (modules/_hub_npc.py, data/npc_functions.json) with a fake database and game server.
python3 -m pytest -q tests/test_hub_npc_unit.py

The freshness tests re-read the server source (../server/src/Godswar.Server) and are skipped where it is absent (VPS)."""
import json
import os
import re
import sys

import pytest

HERE = os.path.dirname(os.path.abspath(__file__))
ED = os.path.dirname(HERE)
sys.path.insert(0, ED)
import build_npc_functions as B  # noqa: E402
from modules import common, world as W, _hub_npc as N, _npc_menu as MENU  # noqa: E402

SRC = B.DEFAULT_SRC
HAVE_SRC = os.path.isdir(SRC)
DOC = json.load(open(N.DATA, encoding="utf-8"))
NO_UNDERSCORE = re.compile(r"[A-Z][a-z]+[A-Z]\w*Dialogue|Godswar\.|NpcKey|\(npc\.")


# ------------------------------------------------------------------------------------------------- the baked data
@pytest.mark.skipif(not HAVE_SRC, reason="no server source here")
def test_data_file_matches_server_source():
    built = B.build(SRC)
    built.pop("switch_applies", None)        # from the B10 catalogue on the Mac, not from the source
    assert built == {k: v for k, v in DOC.items() if k != "switch_applies"}, \
        "data/npc_functions.json is stale: run python3 -I build_npc_functions.py"


def test_switch_applies_words():
    assert set(DOC.get("switch_applies", {}).values()) <= {"Live", "Server restart", "Client publish", "Code release"}


@pytest.mark.skipif(not HAVE_SRC, reason="no server source here")
def test_every_switch_is_a_server_rate():
    src = []
    for dp, _, fs in os.walk(SRC):
        src += [open(os.path.join(dp, f), encoding="utf-8", errors="replace").read() for f in fs if f.endswith(".cs")]
    text = "\n".join(src)
    for name, keys in B.SWITCHES.items():
        for k in keys:
            assert '"%s"' % k in text, "%s: rate %s is not in the server source" % (name, k)


@pytest.mark.skipif(not HAVE_SRC, reason="no server source here")
def test_one_off_npcs_still_named_in_their_files():
    for keys, name, _what, f in B.OTHER:
        src = open(os.path.join(SRC, f), encoding="utf-8").read()
        for k in keys:
            assert k in src, "%s: %s is no longer in %s" % (name, k, f)


def test_known_npcs():
    sc = DOC["scripted"]
    assert [x["name"] for x in sc["Athens_071"]] == ["Title expert: grant titles", "Title expert: title rewards"]
    assert sc["Athens_109"][0]["fn"] == 60 and sc["Athens_109"][0]["switches"] == ["npc.apothecary"]
    assert DOC["services"]["Athens_077"] == "PointExchanger" and "PointExchanger" in DOC["shop_kinds"]
    assert DOC["services"]["Sparta_074"] == "Mall" and "Mall" not in DOC["shop_kinds"]
    assert {b["sub"] for b in DOC["transporters"]["Mycenae_All_013"]} >= {1088, 1093}
    assert sc["Lelantine_Farm_002"][0]["dialogue"] == "KelsisDialogue"      # Class.NpcKey resolved by its class


def test_guards_are_plain_words():
    """'when' guards reach the page; no class or code names in them (help-text house style)."""
    for e in [x for v in DOC["scripted"].values() for x in v] + [x for r in DOC["scripted_rules"] for x in r["functions"]]:
        if e["only_while"]:
            assert not NO_UNDERSCORE.search(e["only_while"]), e["only_while"]


# ------------------------------------------------------------------------------------------------- fake database
class Ctx:
    def __init__(self):
        self.app = object()
        self.catalog = common.CATALOG
        self.query = {}

    def q(self, k, d=""):
        return self.query.get(k, d)


ROUTES = [{"npc_key": "Athens_041", "route_order": 0, "profile": "athens_transporter", "dialog_index": 1, "behavior": 14,
           "subs": [4, 5]}]


def fake_q(ctx, sql):
    s = " ".join(sql.split())
    if "npc_dialogue_bindings" in s:
        return [r for r in ROUTES if "'Athens_041'" in s or "Athens_041" in s]
    if "npc_spawn_references" in s:
        return [{"q": 1014, "role": "responder", "npc": "Athens_001"}, {"q": 1015, "role": "giver", "npc": "Athens_001"}]
    if "FROM npc_teleport_overrides" in s and "DISTINCT" in s:
        return []
    if "FROM npc_teleport_menu" in s and "DISTINCT" in s:
        return []
    if "npc_dialogue_texts" in s:
        return {"npc_key": "X", "display_name": "Name", "description": "Hello"}
    if "server_rates" in s:
        return [{"key": "npc.apothecary", "value": 1, "min": 0, "max": 1, "step": 1, "label": "Apothecary", "unit": "",
                 "description": ""}]
    if "quest_reward_values" in s:
        return {}
    if "map_templates" in s:
        return []
    if "npc_spawn_definitions" in s:
        return {"npc_key": "Athens_109", "map_id": 1, "x": 1, "z": 2}
    return []


@pytest.fixture
def db(monkeypatch):
    monkeypatch.setattr(W, "_q", fake_q)
    monkeypatch.setattr(W, "_version", lambda ctx, parts: "v1")
    monkeypatch.setattr(W, "_map_name", lambda ctx, mid: "Map %s" % mid)
    monkeypatch.setattr(common, "mgmt_port", lambda app: None)
    N._cache.pop(("content", None), None)
    return Ctx()


def test_summary_row(db):
    out = N.summarise(db, [{"npc_key": k} for k in ("Athens_041", "Athens_077", "Athens_001", "Athens_109", "Nobody_1")])
    assert out["Athens_041"]["teleport"] == "12 buttons"
    assert out["Athens_077"]["shop"] == "Point exchanger"
    g, t = (int(x) for x in out["Athens_001"]["quests"].split(" / "))       # + the server quest roster
    assert g >= 1 and t >= 1
    assert out["Athens_109"]["functions"] == "Apothecary" and out["Athens_109"]["switches"] == 1
    assert out["Nobody_1"]["count"] == 0


def test_detail_not_connected(db):
    d = N.detail(db, "Athens_109", 1)
    assert d["connected"] is False and d["not_connected"]
    kinds = [(f["kind"], f["applies"]) for f in d["functions"]]
    assert ("greeting", "Server restart") in kinds and ("scripted", "Code release") in kinds
    assert d["switches"][0]["key"] == "npc.apothecary" and d["switches"][0]["applies"] == "Live"


def test_detail_shop_offline_uses_catalogue(db):
    d = N.detail(db, "Athens_077", 1)
    shop = next(f for f in d["functions"] if f["kind"] == "shop")
    assert shop["applies"] == "Live" and shop["editable_here"] is False and shop["compiled"] is None
    assert shop["catalogue"] and shop["catalogue"]["count"] > 0


def test_detail_teleport_route_and_buttons(db):
    d = N.detail(db, "Athens_041", 1)
    tele = [f for f in d["functions"] if f["kind"] == "teleport"]
    assert len(tele) == 1 and tele[0]["buttons"][0]["target_name"].startswith("Map ")
    assert any(f["kind"] == "route" and f["teleport"] for f in d["functions"])
    assert "target_name" not in DOC["transporters"]["Athens_041"][0]      # the cached code data is not changed


def test_detail_connected_shop(db, monkeypatch):
    monkeypatch.setattr(common, "mgmt_port", lambda app: 9999)
    calls = []

    def http(method, port, path, body=None, timeout=2.0):
        calls.append(path)
        if path == "/npc-content":
            return 200, {"shops": ["PointExchanger"], "npcs": [], "teleports": [], "teleport_menus": {"npcs": []}}
        if path == "/npc-content/shop/PointExchanger":
            return 200, [{"item": 9940, "price": 10, "category": 0, "currency": 5}]
        return 404, None
    monkeypatch.setattr(common, "_http", http)
    N._cache.clear()
    d = N.detail(db, "Athens_077", 1)
    shop = next(f for f in d["functions"] if f["kind"] == "shop")
    assert d["connected"] and shop["editable_here"] and shop["compiled"][0]["charges"] == "honour"
    N.detail(db, "Athens_077", 1)
    assert calls.count("/npc-content") == 1                                # cached 15 s
    N._cache.clear()


def test_detail_server_down_is_not_an_error(db, monkeypatch):
    monkeypatch.setattr(common, "mgmt_port", lambda app: 9999)

    def boom(*a, **k):
        raise OSError("refused")
    monkeypatch.setattr(common, "_http", boom)
    N._cache.clear()
    d = N.detail(db, "Athens_077", 1)
    assert d["connected"] is False
    N._cache.clear()


def test_route_without_key(db):
    assert N.npc_detail(db)["functions"] == []


def test_layer_lists_gm_npcs(db):
    base = {"npcs": [{"npc_key": "Athens_109"}], "gm_npcs": [{"id": 1, "npc_key": "WarField_002", "pos_x": 3, "pos_z": 4, "name": "x"}]}
    out = N.layer(db, 38, base)
    assert out["gm"][0]["x"] == 3 and "WarField_002" in out["by_key"]


def test_type_words(monkeypatch):
    monkeypatch.setattr(MENU, "menu_data", lambda: {"types": {"106": {"const": "NPC_FLAG_SYS_WAREHOUSE"}}})
    assert N.type_words(106) == "Warehouse"
    assert N.type_words(5).startswith("Function")
