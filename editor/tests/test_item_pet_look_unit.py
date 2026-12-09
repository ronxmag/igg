#!/usr/bin/env python3
"""Unit test: CHANGE-ITEM and PET-LOOK (the admin 26 Nov) - "Change item" keeps a gear piece's stats on another item of the same
kind (modules/inventory.py change_plan), "Change appearance" turns a pet into another species and keeps the rest
(modules/pets.py appearance_plan).
  python3 -I tests/test_item_pet_look_unit.py
Pure functions only (no database, no server). The rig proof (real client, server dry run, Undo) is in
docs/evidence/item-pet-look/."""
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
from modules import inventory as INV  # noqa: E402
from modules import pets as P  # noqa: E402
from modules.common import Bad  # noqa: E402

FAIL = []


def step(msg, ok, detail=""):
    print(("ok   " if ok else "FAIL ") + msg + ("" if ok else "  -> " + str(detail)[:600]))
    if not ok:
        FAIL.append(msg)


def raises(fn, text):
    try:
        fn()
    except Bad as e:
        return text in str(e), str(e)
    return False, "no error"


def meta(pid, kind, name=None, overlap=1, minlv=1, egg=None):
    return {"id": pid, "name": name or "item %d" % pid, "kind": kind, "overlap": overlap, "minlv": minlv, "pet_egg": egg}


ROW = {f: None for f in INV.ITEM_FIELDS}
ROW.update(prop_id=1013, stack=1, bound=1, item_quality=20, item_grade=25, item_exp=12345, holy_suit_code=203,
           holy_socket_count=2, attribute1=0, attribute_level1=10, attribute2=40, attribute_level2=10,
           holy_socket1_effect_id=1, holy_socket1_level=5, holy_socket1_value=300, holy_socket2_effect_id=5,
           holy_socket2_level=3, holy_socket2_value=100)
OLD, NEW = meta(1013, "weapon", "Lost Sword"), meta(1032, "weapon", "Storm Longsword", minlv=120)

# ---- every per-item value is kept, only prop_id changes
p = INV.change_plan(ROW, OLD, NEW, (20, 25))
same = all(p["item"][k] == ROW[k] for k in INV.CHANGE_KEEP)
step("change keeps every per-item column and swaps only the item id", same and p["item"]["prop_id"] == 1032, p["item"])
step("nothing adapted, dropped or needed for a same-kind target with full levels",
     not p["adapted"] and not p["dropped"] and not p["needs_drop"], p)
step("the plan lists what is kept (Q/G, attributes, sockets, holy suit, gear EXP, binding)",
     p["kept"] == ["quality Q20, grade 25", "2 append attributes with their levels", "2 holy sockets (2 with a stone)",
                   "holy suit 203", "12,345 gear EXP", "bound"], p["kept"])
step("the old row is not modified", ROW["prop_id"] == 1013)

# ---- compatibility
ok, e = raises(lambda: INV.change_plan(ROW, OLD, meta(2100, "armor", "Light Armor")), "goes in the Weapon slot")
step("a weapon cannot become armour (refused with both slots named)", ok, e)
ok, e = raises(lambda: INV.change_plan(dict(ROW, prop_id=4000), meta(4000, "consume", "Potion"), NEW), "is not gear")
step("a potion cannot be changed", ok, e)
ok, e = raises(lambda: INV.change_plan(ROW, OLD, meta(4000, "consume", "Potion")), "is not gear")
step("a weapon cannot become a potion", ok, e)
ok, e = raises(lambda: INV.change_plan(ROW, OLD, meta(1013, "weapon", "Lost Sword")), "already")
step("the same item is refused", ok, e)
ok, e = raises(lambda: INV.change_plan(ROW, OLD, meta(10300, "weapon", "Egg", egg={"aptitudes": [1]})), "pet egg")
step("a pet egg is refused", ok, e)
ok, e = raises(lambda: INV.change_plan(None, OLD, NEW), "empty")
step("an empty cell is refused", ok, e)
ring = dict(ROW, prop_id=5000)
p = INV.change_plan(ring, meta(5000, "ring"), meta(5001, "ring"), (20, 25))
step("a ring becomes another ring", p["item"]["prop_id"] == 5001 and p["group"] == 8)
p = INV.change_plan(dict(ROW, prop_id=2100), meta(2100, "armor"), meta(2200, "cloth"), (20, 25))
step("armour and cloth share the armour slot", p["item"]["prop_id"] == 2200 and p["group"] == 3)
p = INV.change_plan(dict(ROW, prop_id=14220), meta(14220, "mount"), meta(14221, "mount"), (None, None))
step("a mount becomes another mount; no level list = values kept", p["item"]["item_quality"] == 20 and p["item"]["item_grade"] == 25)

# ---- adaptations: the login projection clamps Q / G to the new template's lists
p = INV.change_plan(ROW, OLD, NEW, (10, 12))
step("quality and grade are lowered to what the new item has (Q10, G12)",
     p["item"]["item_quality"] == 10 and p["item"]["item_grade"] == 12 and len(p["adapted"]) == 2, p["adapted"])
step("the adaptation says why", "has qualities Q1-Q10 only" in p["adapted"][0]["why"], p["adapted"])
p = INV.change_plan(dict(ROW, stack=5), OLD, NEW, (20, 25))
step("a stack above the new item's stack size is lowered", p["item"]["stack"] == 1 and p["adapted"][0]["field"] == "stack", p)

# ---- class stone / elemental attributes: refused unless dropped, never silently
suit = dict(ROW, class_attribute1=200, elemental_attribute1=480, elemental_attribute2=484)
p = INV.change_plan(suit, OLD, NEW, (20, 25), class_ok=False, elemental_ok=False)
step("a target that cannot carry the class stone or elemental attributes asks first",
     [n["key"] for n in p["needs_drop"]] == ["class", "elemental"] and p["item"]["class_attribute1"] == 200, p["needs_drop"])
p = INV.change_plan(suit, OLD, NEW, (20, 25), class_ok=False, elemental_ok=False, drop=["class", "elemental"])
step("with the user's OK they are dropped and listed",
     p["item"]["class_attribute1"] is None and p["item"]["elemental_attribute1"] is None and p["item"]["elemental_attribute2"] is None
     and len(p["dropped"]) == 3 and not p["needs_drop"], p)
p = INV.change_plan(suit, OLD, NEW, (20, 25), class_ok=True, elemental_ok=True)
step("a class-suit target keeps them", p["item"]["class_attribute1"] == 200 and p["item"]["elemental_attribute2"] == 484
     and not p["needs_drop"] and "the class stone" in p["kept"], p)

# ---- time limits
p = INV.change_plan(ROW, OLD, NEW, (20, 25), old_expires="2026-12-01T10:00:00+00:00", new_expiry="7 days")
step("time-limit notes: the old limit ends, the new item's own starts",
     any("does not carry over" in n for n in p["notes"]) and any("lasts 7 days" in n for n in p["notes"]), p["notes"])

# ---- gear groups
step("gear_group: rings 8/9 are one group, non-gear is None",
     INV.gear_group({"kind": "ring"}) == 8 and INV.gear_group({"kind": "cloth"}) == 3 and INV.gear_group({"kind": "consume"}) is None)
step("group_kinds(3) = armor + cloth", INV.group_kinds(3) == ["armor", "cloth"], INV.group_kinds(3))

# ================================================================ pets
SP = {1: {"id": 1, "name": "Rock Elf", "server_name": "Rock Elf", "food": "Omnivore", "max_lifetime": 1500, "in_client": True},
      12: {"id": 12, "name": "Blue Crystal Dragon", "server_name": "Blue Crystal Dragon", "food": "Carnivore", "max_lifetime": 1000,
           "in_client": True},
      50: {"id": 50, "name": "Nope", "food": "Omnivore", "max_lifetime": 1000, "in_client": False}}
PET = {"id": 15, "name": "Rock Elf", "species_id": 1, "remaining_lifetime": 1400}
a = P.appearance_plan(PET, SP[1], SP[12], rename=True)
step("appearance: only the species changes (+ the name when it was the species name)",
     a["sets"] == {"species_id": 12, "name": "Blue Crystal Dragon"}, a)
a = P.appearance_plan(dict(PET, name="Rocky"), SP[1], SP[12], rename=True)
step("a custom name is kept", a["sets"] == {"species_id": 12} and any("Rocky is kept" in n for n in a["notes"]), a)
a = P.appearance_plan(PET, SP[1], SP[12], rename=False)
step("rename off: the name stays", a["sets"] == {"species_id": 12}, a)
step("food and lifetime notes", any("Carnivore" in n for n in a["notes"]) and any("above a Blue Crystal Dragon" in n for n in a["notes"]), a["notes"])
odd = dict(SP[12], id=13, name="Kenny's Dragon")
a = P.appearance_plan(PET, SP[1], odd, rename=True)
step("a species name the pet-name rule refuses keeps the old name, with a note",
     a["sets"] == {"species_id": 13} and any("not a valid pet name" in n for n in a["notes"]), a)
ok, e = raises(lambda: P.appearance_plan(PET, SP[1], SP[1]), "already")
step("the current species is refused", ok, e)
ok, e = raises(lambda: P.appearance_plan(PET, SP[1], SP[50]), "not in the client")
step("a species the client cannot draw is refused", ok, e)
ok, e = raises(lambda: P.appearance_plan(PET, SP[1], None), "not published")
step("an unpublished species is refused", ok, e)

print("ALL OK" if not FAIL else "%d FAILED" % len(FAIL))
sys.exit(1 if FAIL else 0)
