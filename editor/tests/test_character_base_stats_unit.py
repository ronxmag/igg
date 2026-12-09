#!/usr/bin/env python3
"""Unit test (B8 + B9, 8 Dec 2026): base stats of the Character page (modules/_character_base_stats.py) and the 3D
hair / face preview (modules/_character_look3d.py, route character/look3d). No database. The server-source checks
read server/src/Godswar.Server; the 3D build check runs only where the game client and Client-Mods are present.

    python3 -I tests/test_character_base_stats_unit.py
"""
import os
import re
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
sys.path.insert(0, os.path.dirname(HERE))
from modules import _character_base_stats as CBS  # noqa: E402
from modules import _character_identity as CI  # noqa: E402
from modules import _character_look3d as LOOK  # noqa: E402
from modules import character as CH  # noqa: E402
from modules.common import Bad, NotFound  # noqa: E402

FAIL = []
SRV = os.path.join(ROOT, "server", "src", "Godswar.Server")


def step(msg, ok, detail=""):
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)[:500]))
    if not ok:
        FAIL.append(msg)


def read(rel):
    with open(os.path.join(SRV, rel), encoding="utf-8") as f:
        return f.read()


# ---------------------------------------------------------------- B9: defaults come from the server source
create = read("Infrastructure/Characters/PostgresCharacterLifecycleCommandExecutor.Create.cs")
vals = create.split("VALUES", 1)[1]
step("creation writes MaxHP 1500 and MaxMP 177 (literals, not per class)", re.search(r"\b1500,\s*177,\s*transaction_timestamp", vals) is not None)
step("creation has no class-dependent HP / MP (no profession switch near the INSERT)", "MaxHp" not in create and "@maxHp" not in create.lower())
boot = read("State/DatabaseMigrations/LegacySchemaBootstrap.002.sql")
step("column defaults are 1500 / 177", '"MaxHP" integer NOT NULL DEFAULT 1500' in boot and '"MaxMP" integer NOT NULL DEFAULT 177' in boot)
proj = read("State/PostgresCharacterRuntimeItemProjectionSql.DonatorBenefits.cs")
step("real max HP = (base + bonuses) x donator bonus", '(cb."MaxHP" + COALESCE(stats.max_hp, 0))' in proj)
step("real max MP = base + bonuses", 'cb."MaxMP" + COALESCE(stats.max_mp, 0)' in proj)
main = read("State/PostgresCharacterRuntimeItemProjectionSql.cs")
step("learned character skills feed only learned_skill_count, not max HP", main.count("character_skills") == 1 and "learned_skill_count" in main)
fx = read("Packets/PacketBuilder.PlayerStatusEffects.cs")
step("buffs do not raise max HP (status packet echoes the computed maximum)", "stats.MaxHp" in fx and "StatusDataLength).Clear()" in fx)
step("explanation names TP, buffs and skills", all(w in CBS.EXPLAIN for w in ("Talent points", "buff", "learned skills")))
step("attack / defence have no stored base (start at 0)", "ROUND(COALESCE(stats.physical_defense, 0))" in main and "cb.\"Attack\"" not in main)

step("defaults: MaxHP 1500, MaxMP 177", CBS.default_for("MaxHP") == 1500 and CBS.default_for("MaxMP") == 177)
step("defaults are the same for every class", all(CBS.default_for(c, p) == CBS.default_for(c) for c in ("MaxHP", "MaxMP") for p in range(4)))
step("defaults match the page's legal limits (_character_identity LIMITS)", CI.LIMITS["MaxHP"][1] == 1500 and CI.LIMITS["MaxMP"][1] == 177)
step("every base stat column is editable on the page (EDIT + ADVANCED)", all(s["col"] in CH.EDIT for s in CBS.BASE_STATS))
step("every pair column (HP / MP now) is editable", all(s["pair"] in CH.EDIT for s in CBS.BASE_STATS))

b = {"profession": 2, "MaxHP": 900, "MaxMP": 50, "curHP": 900, "curMP": 50}
step("reset all raises both bases, leaves HP now when it is below", CBS.reset_values(b) == {"MaxHP": 1500, "MaxMP": 177})
b = {"profession": 0, "MaxHP": 5000, "MaxMP": 900, "curHP": 4000, "curMP": 100}
step("reset lowers HP now with the base (no HP now above base)", CBS.reset_values(b) == {"MaxHP": 1500, "curHP": 1500, "MaxMP": 177})
step("reset one stat only", CBS.reset_values(b, ["MaxMP"]) == {"MaxMP": 177})
step("nothing to reset at defaults", CBS.reset_values({"profession": 1, "MaxHP": 1500, "MaxMP": 177, "curHP": 10, "curMP": 10}) == {})
step("base at default: HP now above it (from gear) is left alone", CBS.reset_values({"profession": 1, "MaxHP": 1500, "MaxMP": 177, "curHP": 9000, "curMP": 900}) == {})
d = CBS.describe({"profession": 3, "MaxHP": 1500, "MaxMP": 300, "curHP": 1, "curMP": 1})
step("describe flags which stats differ from default", [r["is_default"] for r in d["stats"]] == [True, False])
step("describe explains that only this player changes", "only this player" in d["explain"] and not d["per_class_defaults"])
step("describe lists the stats with no base", {x["key"] for x in d["no_base"]} >= {"physicalAttack", "magicDefense", "hit", "dodge"})

# the save route still guards a reset: base above game limit refused for non-GM, HP now above base refused
try:
    CI.check_limit("MaxHP", 1501)
    step("non-GM base max HP above 1500 refused", False)
except Bad:
    step("non-GM base max HP above 1500 refused", True)

# ---------------------------------------------------------------- B8: 3D look naming and guards
step("look file name", LOOK.rel_for("old", "female", 13, 2) == "looks/old/female_hair0013_head2.glb")
for bad in (("x", "male", 0, 0), ("old", "other", 0, 0), ("old", "male", -1, 0), ("old", "male", 0, 10)):
    try:
        LOOK.rel_for(*bad)
        step("bad look %r refused" % (bad,), False)
    except Bad:
        step("bad look %r refused" % (bad,), True)
try:
    LOOK.cache_path("looks/old/../../x.glb")
    step("cache path traversal refused", False)
except Bad:
    step("cache path traversal refused", True)

if LOOK.can_build():
    from modules import graphics
    old_out = graphics.OUT
    with tempfile.TemporaryDirectory() as tmp:
        graphics.OUT = tmp
        try:
            rel, p, built = LOOK.get("old", "female", 13, 2)
            blob = open(p, "rb").read()
            step("3D look built from the client (old set, female hair 13, face 2)", built and blob[:4] == b"glTF" and len(blob) > 10000, len(blob))
            step("built look names the head and hair meshes", b"female_head_0002" in blob and b"female_hair_0013" in blob)
            rel2, p2, built2 = LOOK.get("old", "female", 13, 2)
            step("second request is served from the cache", not built2 and p2 == p)
            rel3, p3, _ = LOOK.get("new", "male", 150, 4)
            step("new set builds a new-only hair (male 150)", open(p3, "rb").read()[:4] == b"glTF")
            try:
                LOOK.get("old", "male", 9990, 0)
                step("missing hair -> NotFound", False)
            except NotFound:
                step("missing hair -> NotFound", True)
        finally:
            graphics.OUT = old_out
else:
    print("skip 3D build: no game client / Client-Mods here")

# a server without the client: the nearest prebuilt look (same hair, face 0) with a note
from modules import graphics  # noqa: E402
old = (graphics.CLIENT, graphics.OUT)
with tempfile.TemporaryDirectory() as tmp:
    graphics.CLIENT, graphics.OUT = os.path.join(tmp, "noclient"), tmp
    try:
        os.makedirs(os.path.join(tmp, "models", "looks", "old"))
        open(os.path.join(tmp, "models", "looks", "old", "male_hair0014_head0.glb"), "wb").write(b"glTF")
        near = LOOK.nearest("old", "male", 14, 3)
        step("nearest prebuilt: same hair at face 0", near and near[0].endswith("male_hair0014_head0.glb") and "face shown: 0" in near[2], near)
        step("nothing near -> None", LOOK.nearest("old", "male", 20, 3) is None)
    finally:
        graphics.CLIENT, graphics.OUT = old

# a server without the client and without a prebuilt look says so plainly
from modules import graphics  # noqa: E402
old = (graphics.CLIENT, graphics.OUT)
with tempfile.TemporaryDirectory() as tmp:
    graphics.CLIENT, graphics.OUT = os.path.join(tmp, "noclient"), tmp
    try:
        LOOK.get("old", "male", 0, 0)
        step("no client, nothing prebuilt -> NotFound", False)
    except NotFound as e:
        step("no client, nothing prebuilt -> NotFound", "prebuilt" in str(e), e)
    graphics.CLIENT, graphics.OUT = old

print("\n%d failed" % len(FAIL) if FAIL else "\nall passed")
sys.exit(1 if FAIL else 0)
