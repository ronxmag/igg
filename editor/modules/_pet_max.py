"""modules/_pet_max.py - "Max this pet" and "Auto-skill" for the pets page (the admin, 26 Nov 2026). Pure functions, no
database: pets.py hands in the published content (sim_content, skill_library, aptitude / species / hatch rows).

Max this pet: the best state real Pet Manager play can reach, with every number from the server's data or the Pet
Manager calculator (_pet_sim.py / _pet_plan.py), nothing typed in by hand:
  * nature (aptitude) = the highest published aptitude (16 Transcendent; pet_content_aptitude_definitions), so the
    innate talents are all five (mask 31, ck_character_pets_quality_innate_talents) and the hatch values are that
    nature's best: Basic total = maximum_initial_savvy, growth total = maximum_total_growth (both split evenly over the
    six stats like the server's hatch), rank = the best published hatch outcome (pet_content_hatch_rank_steps);
  * rebirths: the calculator's rebirth model (PetRebirthSpiritPolicy, simulate_rebirths) run for every rebirth the
    server allows (pet_content_settings.maximum_rebirth_count, 100) with 5 Rebirth Spirits and the top roll: growth
    acceleration +0.20 per stat per rebirth; done = 100, attempts left = 0; the growth is revealed (Growth check);
  * merges: the calculator's merge model (PetMergeSavvyPolicy / PetMergeRankPolicy, simulate_merges), one merge at a
    time with 5 Merge Spirits and the top roll, with a GENERATED partner (see partner modes), until the rank reaches
    the server's cap (pet_content_settings.maximum_rank 655.35) or the asked number of merges is done. Merges change
    only Basic savvy and rank (the server's merge commit writes completed_pet_merges + rank + Basic, nothing else);
  * level = pet_content_settings.maximum_level (120), EXP 0, Added = level x (growth + acceleration);
  * Soul Contract stage 6 (PetSoulContractRules.MaximumStage), energy 100/100 (both hatch inserts write 100),
    amity and satiety 100 (the client's 0-100 bytes), lifetime = the species' largest lifetime value, skill cells
    12 opened / 12 available (pet_content_settings.maximum_skill_count).
Basic savvy has no cap of its own in the game (the wire is 32 bits): it is what the merges give, so the merge count
decides it. The default merge count is the smallest one that takes the rank to 655.35.

Partner modes (the generated merge pet):
  * "twin" (default): before every merge the partner is a generated pet exactly like the pet itself at that moment
    (same Basic, rank, growth, acceleration, level 120) of the species with the largest merge factor (Pet_Alter
    typePoint, 2.6). That is the best partner a player can bring, so every merge gives the most the formulas allow.
  * "fresh": one generated hatchling for every merge: the best species, the top nature at its best hatch, level 120,
    100 rebirths (_pet_plan.fictitious_pet quality "max"). Real values too, but the gains fall off as the pet
    outgrows the partner (the formulas compare the two), so the rank stops far below the cap.

Auto-skill: 12 different skill families (never two tiers of one family; any family on any pet, PET-ANY-SKILL),
each at the family's top tier that a skill book teaches, chosen by this rule:
  1. only families the server applies: the effect is one of the owner-stat channels of
     PostgresCharacterPetLearnedSkillProjectionSql (effects 43-48, the pet's own savvy, are not applied and are left out)
     and the skill is a published runtime skill;
  2. a family's strength = its top booked tier's value at the pet's rank (Pet_Skill.xml Restrict / Values, the same
     numbers the server's pet_skill_curve_steps hold); values of one channel are summed by the server
     (stat_totals SUM), so two families of one channel both count;
  3. the channels are taken in a fixed order that follows the owner's class (CHANNELS_PHYSICAL for Warrior and
     Champion, CHANNELS_MAGIC for Priest and Mage): damage first, then crit, life drain, HP and defence; in each
     channel the strongest family wins; when every channel has one and cells are left, the second-strongest family of
     each channel follows in the same order.
"""
from decimal import Decimal as D

from . import _pet_sim as PS

# effect code (Pet_Skill.xml Effect) -> owner stat of the server's projection (PostgresCharacterPetLearnedSkillProjectionSql)
EFFECT_STAT = {0: "max_hp", 1: "max_mp", 2: "hit", 3: "dodge", 4: "physical_attack", 5: "physical_defense",
               6: "magic_attack", 7: "magic_defense", 8: "critical", 9: "critical_resistance", 10: "damage_absorb",
               13: "hp_recovery", 14: "mp_recovery", 15: "status_hit", 16: "status_resistance",
               19: "ignore_physical_defense", 20: "ignore_magic_defense", 21: "physical_damage_bonus",
               22: "magic_damage_bonus", 23: "physical_append_damage", 24: "magic_append_damage",
               25: "critical_damage_percent", 26: "critical_damage_flat", 29: "physical_flat_absorption",
               30: "magic_flat_absorption", 32: "critical_damage_flat_reduction", 34: "life_absorption_flat",
               37: "damage_rebound", 38: "damage_rebound_flat"}
PERCENT_EFFECTS = {19, 20, 21, 22, 25, 37}     # stored as fractions (0.041 = 4.1 %) in Pet_Skill.xml Values
VAMPIRIC_TYPE = 428                            # effect 34 as a fraction: 'life_absorption' (the projection's special case)

_COMMON_TAIL = ["max_hp", "damage_absorb", "hit", "critical_resistance", "dodge", "critical_damage_flat_reduction",
                "damage_rebound_flat", "damage_rebound", "status_hit", "status_resistance", "hp_recovery", "max_mp",
                "mp_recovery"]
CHANNELS_PHYSICAL = ["physical_damage_bonus", "physical_attack", "physical_append_damage", "ignore_physical_defense",
                     "critical_damage_percent", "critical", "critical_damage_flat", "life_absorption",
                     "life_absorption_flat", "max_hp", "damage_absorb", "physical_defense", "magic_defense",
                     "physical_flat_absorption", "magic_flat_absorption"] + _COMMON_TAIL + \
    ["magic_damage_bonus", "magic_attack", "magic_append_damage", "ignore_magic_defense"]
CHANNELS_MAGIC = ["magic_damage_bonus", "magic_attack", "magic_append_damage", "ignore_magic_defense",
                  "critical_damage_percent", "critical", "critical_damage_flat", "life_absorption",
                  "life_absorption_flat", "max_hp", "damage_absorb", "physical_defense", "magic_defense",
                  "physical_flat_absorption", "magic_flat_absorption"] + _COMMON_TAIL + \
    ["physical_damage_bonus", "physical_attack", "physical_append_damage", "ignore_physical_defense"]
MAGIC_CLASSES = {2, 3}                         # common.CLASS_NAMES: 2 Priest, 3 Mage


def _dedupe(seq):
    out = []
    for x in seq:
        if x not in out:
            out.append(x)
    return out


def channel_of(entry):
    """The owner stat a pet skill feeds on the server, or None when the server does not apply it."""
    e = entry.get("effect")
    if e is None:
        return None
    if int(e) == 34 and int(entry.get("type", -1)) == VAMPIRIC_TYPE:
        return "life_absorption"
    return EFFECT_STAT.get(int(e))


def value_at(entry, rank_h):
    """Pet_Skill.xml: the Values entry of the highest Restrict (pet rank, whole points) not above the rank."""
    rs, vs = entry.get("restrict") or [], entry.get("values") or []
    best = None
    for r, v in zip(rs, vs):
        if PS.h(r) <= int(rank_h):
            best = v
    return D(str(best)) if best is not None else D(0)


def auto_skills(lib, books, rank_h, class_id, cells=12):
    """lib: skill_library(rb); books: {tier head id: [book item ids]} (sim_content books). Returns the picks
    [{id, name, family, type, tier, channel, value}] in cell order and the candidates per channel."""
    skills = lib["skills"]
    order = _dedupe(CHANNELS_MAGIC if int(class_id or 0) in MAGIC_CLASSES else CHANNELS_PHYSICAL)
    by_channel = {}
    for t, f in lib["families"].items():
        tiers = {int(p): int(hid) for p, hid in (f.get("tiers") or {}).items()}
        if not tiers:
            continue
        top = max(tiers)
        booked = [p for p, hid in tiers.items() if not books or hid in books]
        if not booked or max(booked) != top:
            continue                     # the top tier is not taught by any skill book: not reachable in game
        e = skills.get(tiers[top]) or {}
        ch = channel_of(e)
        if ch is None or not e.get("published", True):
            continue
        by_channel.setdefault(ch, []).append({"id": tiers[top], "name": e.get("name"), "family": e.get("family"),
                                             "type": int(t), "tier": top, "channel": ch, "value": value_at(e, rank_h)})
    for ch in by_channel:
        by_channel[ch].sort(key=lambda x: (-x["value"], x["type"]))
    order += sorted(ch for ch in by_channel if ch not in order)
    picks = []
    depth = 0
    while len(picks) < cells and any(len(v) > depth for v in by_channel.values()):
        for ch in order:
            if len(picks) >= cells:
                break
            lst = by_channel.get(ch) or []
            if len(lst) > depth:
                picks.append(lst[depth])
        depth += 1
    return picks, by_channel


# ------------------------------------------------------------------------------------------------ max this pet
def _even(total_h):
    base, rem = divmod(int(total_h), 6)
    return [base + (1 if i < rem else 0) for i in range(6)]


def _even6(total):
    """A decimal total -> six rates in hundredths that sum exactly to it (reborn._growth_vector, the hatch's split)."""
    return [D(x) / 100 for x in _even(PS.h(total))]


def best_partner_species(c, species_ids):
    """The published species with the largest merge factor (Pet_Alter typePoint); ties -> the lowest id."""
    cand = [(c["factors"].get(int(s), 0), -int(s)) for s in species_ids if int(s) in c["factors"]]
    if not cand:
        raise PS.SimError("no species has a merge factor")
    return -max(cand)[1]


def max_plan(c, apt, hatch_ranks, species, partner_species, merges=None, partner="twin", spirits=5, fresh_partner=None,
             merge_cap=2000):
    """The Max-this-pet target. c: sim_content; apt: the top aptitude row of aptitude_info; species: species_info row.
    merges: None = until the rank reaches the cap; an int = exactly that many. Returns the target state + the trail."""
    if partner not in ("twin", "fresh"):
        raise PS.SimError("partner must be twin or fresh")
    level = int(c["max_level"])
    nreb = int(c["max_rebirths"])
    basic = _even(PS.h(apt["savvy"][1]))
    growth = _even6(apt["growth"][1])
    hr = sorted(PS.h(x) for x in hatch_ranks or []) or [0]
    rank = hr[-1]
    # 1. every rebirth, 5 Rebirth Spirits, top roll (simulate_rebirths keeps Basic and rank; level after = max level)
    rb = PS.simulate_rebirths(c, {"completed": 0, "growth": [str(g) for g in growth], "accel": [0] * 6,
                                  "soul_contract_stage": 6, "rebirths_remaining": nreb}, nreb, spirits, "max", level)
    accel_h = rb["accel"]
    accel = [D(a) / 100 for a in accel_h]
    added_h = PS.added_of(level, growth, accel)
    # 2. merges, one at a time
    trail = []
    target = None if merges is None else int(merges)
    if target is not None and (target < 0 or target > 65535):
        raise PS.SimError("merges must be 0..65,535 (the client field is 16 bits)")
    n = 0
    limit = target if target is not None else merge_cap
    while n < limit:
        if target is None and rank >= c["max_rank_h"]:
            break
        if partner == "twin":
            par = {"species": partner_species, "basic": [PS.un(x) for x in basic], "rank": PS.un(rank),
                   "added": [PS.un(x) for x in added_h]}
        else:
            par = dict(fresh_partner, species=partner_species)
        r = PS.simulate_merges(c, {"basic": [PS.un(x) for x in basic], "rank": PS.un(rank), "level": level}, par, 1,
                               spirits, "max", "max")
        gain = sum(r["basic"]) - sum(basic)
        rgain = r["rank"] - rank
        basic, rank = r["basic"], r["rank"]
        n += 1
        if n <= 3 or n % 25 == 0:
            trail.append({"merge": n, "basic_total": PS.un(sum(basic)), "rank": PS.un(rank)})
        if gain == 0 and rgain == 0 and target is None:
            trail.append({"merge": n, "stalled": True})
            break
    trail.append({"merge": n, "basic_total": PS.un(sum(basic)), "rank": PS.un(rank), "final": True})
    return {"aptitude": int(apt["id"]), "level": level, "rank": PS.un(rank), "best_hatch_rank": PS.un(hr[-1]),
            "basic": [PS.un(x) for x in basic], "basic_hatch_total": PS.un(PS.h(apt["savvy"][1])),
            "growth": [str(g) for g in growth], "accel": [PS.un(a) for a in accel_h],
            "added": [str((g + a) * level) for g, a in zip(growth, accel)],
            "merges": n, "rebirths": nreb, "rebirths_remaining": 0, "soul_contract_stage": 6,
            "energy": 100, "amity": 100, "satiety": 100, "lifetime": max(species.get("lifetime_values") or [0]) or None,
            "cells": int(c.get("max_cells") or 12), "partner": partner, "partner_species": partner_species,
            "spirits": spirits, "merge_trail": trail}
