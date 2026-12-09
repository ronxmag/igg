#!/usr/bin/env python3
"""Build editor/data/maxer-lab.json for the Build lab page (modules/maxlab.py, static/modules/maxlab.js).

The editor never reads tools/ at run time: this script copies what the page needs out of the maxer simulator
(tools/maxer-sim: level-200 build sheets, class skills, pet skill and mount tables) and the server's regeneration table,
drops the research columns (sources, notes), and stamps the git commit it was built from.

    git -C godswar-dev archive main tools/maxer-sim | tar -x -C /tmp/ms
    python3 -I editor/tools/build_maxer_data.py --src /tmp/ms/tools/maxer-sim --commit $(git -C godswar-dev rev-parse --short main)

Without --src it uses tools/maxer-sim of this checkout. stdlib only. It checks itself: every build's pet learned-skill
values must come out of the pet table exactly, and the Lv200 regeneration row must match the builds' derived regen.
"""
import argparse
import csv
import datetime
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
EDITOR = os.path.dirname(HERE)
REPO = os.path.dirname(EDITOR)
OUT = os.path.join(EDITOR, "data", "maxer-lab.json")
REGEN_CS = os.path.join(REPO, "server", "src", "Godswar.Server", "State", "PlayerRecoveryCatalog.cs")

# pet skill channel -> build stat key; None = the server applies nothing in combat (the reason is shown on the page)
PET_CHANNELS = {
    "max_hp": "max_hp", "max_mp": "max_mp", "physical_attack": "phys_attack", "magic_attack": "magic_attack",
    "physical_defense": "phys_def", "magic_defense": "magic_def", "hit": "hit", "dodge": "dodge", "critical": "crit",
    "critical_resistance": "crit_res", "physical_damage_bonus": "phys_damage_bp", "magic_damage_bonus": "magic_damage_bp",
    "physical_append_damage": "phys_append", "magic_append_damage": "magic_append", "ignore_physical_defense": "ignore_phys_def_bp",
    "ignore_magic_defense": "ignore_magic_def_bp", "critical_damage_percent": "crit_damage_bp", "critical_damage_flat": "crit_damage_flat",
    "critical_damage_flat_reduction": "crit_damage_flat_reduction", "physical_flat_absorption": "phys_flat_absorb",
    "magic_flat_absorption": "magic_flat_absorb", "life_absorption": "life_absorb_bp", "life_absorption_flat": "life_absorb_flat",
    "damage_rebound": "rebound_bp", "damage_rebound_flat": "rebound_flat", "hp_recovery": "hp_recovery", "mp_recovery": "mp_recovery",
}
PET_DEAD = {
    "damage_absorb": "Does nothing in combat: the server counts this pet skill nowhere in damage.",
    "status_hit": "Only matters for status effects in a few events, not ordinary fights.",
    "status_resistance": "Only matters for status effects in a few events, not ordinary fights.",
}
PET_SELF = "Raises the pet's own savvy, which the server does not use yet: it adds nothing to the owner."
SUITS = {   # the research wording -> short plain text
    "Any damage dealer (Warrior/Champion/Mage)": "Any damage dealer",
    "Tank/PvP (player attackers only)": "Tank, PvP (hurts player attackers only)",
    "Mage/Priest (MP sustain)": "Mage, Priest (MP)",
    "Mage/Priest (magic DPS); not Priest heals": "Mage, Priest (magic damage; heals do not scale)",
    "Warrior/Champion (physical DPS)": "Warrior, Champion (physical damage)",
    "Any (survival); Priest healer / tank": "Any (survival), Priest healer, tank",
    "Pet-self (feeds Owner Merge / trait gates) UNSURE applied": "The pet itself",
}
BUILD_PET_RANK = 3.60      # builds-README: no merges, best hatch rank; every skill uses its rank-0 step


def num(v):
    v = (v or "").strip()
    if v == "":
        return None
    m = re.match(r"^(-?[\d.]+) bp\b", v)        # percent rows read "690 bp (6.9%)": keep basis points
    f = float(m.group(1) if m else v)
    return int(f) if f == int(f) else f


def load_builds(src):
    d = json.load(open(os.path.join(src, "data", "builds.json"), encoding="utf-8"))
    out = []
    for b in d["builds"]:
        a = b["allocation"]
        out.append({
            "id": b["id"], "class": b["class"], "profession": b["profession"], "archetype": b["archetype"], "level": b["level"],
            "tier": b["talent_tier"], "merge": bool(b["owner_merge"]), "stats": b["stats"],
            "regen": {"hp": b["derived"]["hp_regen_per_6s"], "mp": b["derived"]["mp_regen_per_6s"]},
            "layers": b["breakdown"],
            "gear": [{"slot": int(k), "name": g["name"], "quality": g["quality"], "grade": g["grade"]} for k, g in sorted(a["gear"].items(), key=lambda x: int(x[0]))],
            "talents": {"ranks": a["talents"]["ranks"], "tp": a["talents"]["tp_budget"], "tp_unspent": a["talents"]["tp_unspent"],
                        "level_gate": a["talents"]["highest_level_gate"]},
            "pet_skills": [{"family": s["name"], "stat": s["stat"], "value": s["value"]} for s in a["pet"]["learned_skills"]],
            "pet": {k: b["pet"][k] for k in ("aptitude", "level", "rank", "effective_savvy_per_stat")},
            "pet_in_stats": b["pet_bonus"]["learned_skills_in_stats"],
            "owner_merge": b["pet_bonus"]["owner_merge"]["delta"],
            "mount_q20g25": b["mount_bonus"]["editor_q20g25"]["delta"],
        })
    return d["meta"], out


def load_pets(src):
    fams = {}
    for r in csv.DictReader(open(os.path.join(src, "docs", "e-pets.csv"), encoding="utf-8")):
        f = fams.get(r["family"])
        ch = r["stat_channel"]
        if f is None:
            key = PET_CHANNELS.get(ch)
            why = PET_DEAD.get(ch) or (PET_SELF if r["effect_kind"] == "pet_self_savvy" or ch.startswith("pet_own_") else None)
            f = fams[r["family"]] = {"family": r["family"], "channel": ch, "key": key if not why else None, "works": not why and key is not None,
                                     "why": why, "suits": SUITS.get(r["suits_class"], r["suits_class"]), "learn": r["learn_trait_req"],
                                     "tiers": {}}
        f["tiers"].setdefault(int(r["tier"]), []).append([num(r["min_pet_rank"]), num(r["magnitude"])])
    out = []
    for f in fams.values():
        f["tiers"] = [{"tier": t, "steps": sorted(s)} for t, s in sorted(f["tiers"].items())]
        out.append(f)
    return out


def pet_value(fam, rank):
    top = fam["tiers"][-1]["steps"]
    v = top[0][1]
    for mr, val in top:
        if mr <= rank:
            v = val
    return v


def load_mounts(src):
    mounts, gear = [], []
    for r in csv.DictReader(open(os.path.join(src, "docs", "e-mounts.csv"), encoding="utf-8")):
        if r["kind"] == "mount":
            hp = re.search(r"MaxHP Q1/Q10/Q20=(\d+)/(\d+)/(\d+)", r["combat_stats"])
            mounts.append({"id": int(r["item_id"]), "name": r["name"], "level": int(r["min_level"]), "plus": int(r["strengthened_plus_N"] or 0),
                           "speed": [num(r["Q1"]), num(r["Q10"]), num(r["Q20"])],
                           "max_hp": [int(x) for x in hp.groups()] if hp else [0, 0, 0],
                           "graded": "MainAttribute" in r["grade_effect"] or "only Erebus" in r["grade_effect"]})
        elif r["kind"].startswith("mount"):
            gear.append({"id": int(r["item_id"]), "kind": r["kind"], "name": r["name"], "level": int(r["min_level"]),
                         "stat": r["quality_stat"], "values": [num(r["Q1"]), num(r["Q10"]), num(r["Q20"])]})
    return {"mounts": mounts, "gear": gear}


def plain_effect(e, kind=""):
    """One short plain sentence for the page (house style: no code names, setting names or research notes)."""
    e = e or ""
    if "NO EFFECT" in e or "broken" in kind or "NOT applied" in e:
        return "Does nothing at levels 6-10 on this server; level 5 works."
    out = []
    m = re.search(r"DoT (\w+): (\d+) flat x(\d+) every (\d+)ms", e)
    if m:
        out.append("%s: %s damage x%s, every %g s" % (m[1], m[2], m[3], int(m[4]) / 1000))
    m = re.search(r"heal (\d+) x", e)
    if m:
        out.append("Heals %s (magic attack does not raise it)" % m[1])
    m = re.search(r"HoT (\d+) HP/s x(\d+)s", e)
    if m:
        out.append("then %s HP a second for %s s" % (m[1], m[2]))
    m = re.search(r"^(Holy Ward|Five-star Form|Mana Shield|Gaia Care|Sacred Zeal): ([^(]+)", e)
    if m:
        out.append("%s: %s" % (m[1], m[2].strip().replace("phys&magic", "physical and magic").replace("phys ", "physical ")))
    m = re.search(r"^(Stun|Freeze|Silence|Shackle|ExposeArmor) status \d+: (\d+)s", e)
    if m:
        out.append("%s for %s s; lands half the time on players" % (m[1].replace("ExposeArmor", "Expose armour"), m[2]))
    m = re.search(r"stun-on-hit status \d+: (\d+)ms", e)
    if m:
        out.append("Can stun for %g s (half the time)" % (int(m[1]) / 1000))
    if "ground field" in e:
        out.append("Ground field: 11 hits over 10 s" + ("; never hits players" if "PvP never" in e else "; half damage on players"))
    if "Blinded" in e:
        out.append("Blinds monsters (lower hit)")
    return "; ".join(out)


def load_skills(src):
    out = {}
    for r in csv.DictReader(open(os.path.join(src, "data", "skills.csv"), encoding="utf-8")):
        out.setdefault(r["class"], []).append({
            "id": int(r["skill_id"]), "name": r["name"], "level": int(r["level"]), "max_level": int(r["max_level"]),
            "mp": int(r["mp"]), "cooldown_ms": int(r["cooldown_ms"]), "cast_ms": int(r["cast_ms"] or 0),
            "stiff_ms": int(r["client_stiff_ms"] or 0), "gcd_ms": int(r["client_global_cd_ms"] or 0),
            "range": num(r["range"]), "aoe": num(r["aoe_radius"]), "targets": num(r["max_targets"]) if re.match(r"^[\d.]+$", r["max_targets"] or "") else None,
            "kind": r["damage_kind"], "power": num(r["coefficient"]) or 0, "flat": num(r["flat"]) or 0,
            "effect": plain_effect(r["effect"], r["damage_kind"]), "pvp": r["pvp_hits_players"]})
    return out


def load_regen(path):
    """PlayerRecoveryCatalog.cs: per level 1-200 and class (Warrior, Champion, Priest, Mage) the HP and MP per 6 s pulse."""
    text = open(path, encoding="utf-8").read()
    out = {}
    for key, name in (("hp", "HpByLevelAndProfession"), ("mp", "MpByLevelAndProfession")):
        body = re.search(name + r"\s*=\s*\{(.*?)\};", text, re.S).group(1)
        rows = [[int(x) for x in m.split(",")] for m in re.findall(r"\{\s*([\d,\s]+?)\s*\}", body)]
        if len(rows) != 200 or any(len(r) != 4 for r in rows):
            raise SystemExit("unexpected %s table shape (%d rows)" % (name, len(rows)))
        out[key] = rows
    return out


def selfcheck(builds, pets, regen):
    by = {f["family"]: f for f in pets}
    for b in builds:
        for s in b["pet_skills"]:
            v = pet_value(by[s["family"]], BUILD_PET_RANK)
            if abs(v - s["value"]) > 1e-6:
                raise SystemExit("pet table mismatch: %s %s %s != %s" % (b["id"], s["family"], v, s["value"]))
        row = regen["mp"][b["level"] - 1][b["profession"]]
        if row + int(b["stats"].get("mp_recovery") or 0) != b["regen"]["mp"]:
            raise SystemExit("regen mismatch for %s: %d + %s != %d" % (b["id"], row, b["stats"].get("mp_recovery"), b["regen"]["mp"]))


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", default=os.path.join(REPO, "tools", "maxer-sim"))
    ap.add_argument("--regen", default=REGEN_CS)
    ap.add_argument("--commit", default="", help="the git commit the --src tree came from (stamped into the output)")
    ap.add_argument("--out", default=OUT)
    a = ap.parse_args(argv)
    meta, builds = load_builds(a.src)
    pets = load_pets(a.src)
    regen = load_regen(a.regen)
    selfcheck(builds, pets, regen)
    doc = {"source": {"maxer_sim_commit": a.commit or "unknown", "built": datetime.date.today().isoformat(),
                      "content": meta["sources"].get("dump"), "pet_rank_in_builds": BUILD_PET_RANK},
           "builds": builds, "pets": pets, "mounts": load_mounts(a.src), "skills": load_skills(a.src), "regen": regen}
    with open(a.out, "w", encoding="utf-8") as f:
        json.dump(doc, f, separators=(",", ":"), sort_keys=False)
        f.write("\n")
    print("wrote %s: %d builds, %d pet families, %d mounts, %d skill rows (%d KB)" % (
        a.out, len(builds), len(pets), len(doc["mounts"]["mounts"]), sum(len(v) for v in doc["skills"].values()), os.path.getsize(a.out) // 1024))


if __name__ == "__main__":
    sys.exit(main())
