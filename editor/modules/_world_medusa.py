"""modules/_world_medusa.py - Medusa Island: monsters, drops, honour table, titles (World > Medusa Island).

Moved out of modules/world.py unchanged (editor overhaul, Phase 1) so separate owners never edit the same file. The
routes stay on the World module (same URLs: /api/m/world/...). Helpers are read through `W.` at call time, so tests
that replace W._q / W._write still reach this code. world.py imports this file at its end and re-exports its names.
"""
import json
import math
import os
import re
import struct

from . import common, world as W
from .common import Bad, Refused, NotFound, lit, ident


# =========================================================================== Medusa Island
MEDUSA_MONSTER_COLS = {"monster_level": (1, 200), "maximum_health": (1, W.INT_MAX), "score": (0, 10000),
                       "movement_speed_basis_points": (1, 10000), "corpse_without_loot_ms": (1000, 300000),
                       "corpse_with_loot_ms": (1000, 300000), "pet_experience": (0, 100_000_000)}


@W.M.get("medusa")
def medusa(ctx):
    d = W._q(ctx, """json_build_object(
        'monsters', (SELECT coalesce(json_agg(to_jsonb(m) || jsonb_build_object('version', %s, 'loot_version', %s)
             ORDER BY m.template_alias, m.difficulty), '[]') FROM medusa_monster_rules m),
        'loot', (SELECT coalesce(json_agg(to_jsonb(l) ORDER BY l.difficulty, l.template_alias, l.loot_index), '[]') FROM medusa_monster_loot_rules l),
        'rewards', (SELECT coalesce(json_agg(to_jsonb(r) ORDER BY r.difficulty, r.reward_kind, r.threshold), '[]') FROM medusa_completion_reward_rules r),
        'reward_versions', json_build_object('1', %s, '2', %s, '3', %s),
        'titles', (SELECT coalesce(json_agg(to_jsonb(tt) || jsonb_build_object('version', %s) ORDER BY tt.title), '[]')
             FROM medusa_reward_title_definitions tt),
        'settings', (SELECT to_jsonb(s) FROM medusa_instance_settings s WHERE instance_key = 'medusa'))""" % (
        W._ver_expr(_medusa_monster_parts("m.difficulty", "m.template_alias", raw=True)),
        W._ver_expr(_medusa_loot_parts("m.difficulty", "m.template_alias", raw=True)),
        W._ver_expr(_medusa_reward_parts(1)), W._ver_expr(_medusa_reward_parts(2)), W._ver_expr(_medusa_reward_parts(3)),
        W._ver_expr(_title_parts("tt.title"))))
    d["difficulty"] = W.DIFFICULTY
    d["problems"] = W._problems(ctx, "medusa")
    # The game's English name and template of each Medusa monster (server MedusaIslandRosterTemplates, dumped to
    # data/medusa-roster.json): the page shows the name and keeps the alias and template key for hover only.
    roster = _medusa_roster()
    for m in d.get("monsters") or []:
        r = roster.get(m.get("template_alias")) or {}
        m["name"] = r.get("name") or m.get("template_alias", "").replace("-", " ")
        m["template"] = r.get("normal_template") if int(m.get("difficulty") or 1) == 1 else r.get("enhanced_template")
    d["names"] = {k: v.get("name") for k, v in roster.items()}
    # Max HP can also come from an HP curve on Monster stats & curve (map 204 = Normal, 200 = Enhanced + Mythic): say so.
    try:
        d["hp_curves"] = W._q(ctx, "(SELECT coalesce(json_object_agg(map_id, to_char(updated_at AT TIME ZONE 'Australia/Brisbane', "
                                   "'DD Mon HH24:MI')), '{}') FROM public.monster_curves WHERE map_id IN (200, 204) AND stat = 'hp')") or {}
    except Exception:          # noqa: BLE001 - a server before W27 has no curves table
        d["hp_curves"] = {}
    return d


def _medusa_roster():
    try:
        with open(os.path.join(common.HERE, "data", "medusa-roster.json"), encoding="utf-8") as f:
            return {r["alias"]: r for r in json.load(f).get("roster") or []}
    except (OSError, ValueError, KeyError):
        return {}


def _medusa_monster_parts(dif, alias, raw=False):
    return [("medusa_monster_rules", "difficulty = %s AND template_alias = %s" % ((dif, alias) if raw else (int(dif), lit(alias))),
             "template_alias")]


def _medusa_loot_parts(dif, alias, raw=False):
    return [("medusa_monster_loot_rules", "difficulty = %s AND template_alias = %s" % ((dif, alias) if raw else (int(dif), lit(alias))),
             "loot_index")]


def _medusa_reward_parts(dif):
    return [("medusa_completion_reward_rules", "difficulty = %s" % dif, "reward_kind, threshold")]


def _title_parts(t):
    return [("medusa_reward_title_definitions", "title = %s" % t, "title")]


def _alias(ctx, b):
    dif = W._int(b.get("difficulty"), 1, 3, "difficulty")
    alias = W._text(b.get("template_alias"), "Medusa monster", 64, rx=r"^[A-Za-z0-9_\-]+$")
    if not W._v(ctx, "(SELECT EXISTS (SELECT 1 FROM medusa_monster_rules WHERE difficulty = %d AND template_alias = %s))"
              % (dif, lit(alias))):
        raise Bad("no Medusa monster %s on difficulty %d (the roster is fixed in the server)" % (alias, dif))
    return dif, alias


@W.M.post("medusa/monster")
def medusa_monster(ctx):
    """POST {difficulty, template_alias, version, values: {monster_level, maximum_health, score, movement_speed_basis_points,
    corpse_without_loot_ms, corpse_with_loot_ms, pet_experience}} - the roster itself (which monsters) is fixed."""
    b = ctx.body
    dif, alias = _alias(ctx, b)
    vals = {}
    for c, v in (b.get("values") or {}).items():
        if c not in MEDUSA_MONSTER_COLS:
            raise Bad("%s is not a Medusa monster value this page edits" % c)
        lo, hi = MEDUSA_MONSTER_COLS[c]
        vals[c] = W._int(v, lo, hi, c.replace("_", " "), null=c.startswith("corpse"))
    if not vals:
        raise Bad("nothing to change")
    wo, wl = vals.get("corpse_without_loot_ms"), vals.get("corpse_with_loot_ms")
    if wo is not None and wl is not None and wl < wo:
        raise Bad("the corpse with loot must stay at least as long as the corpse without loot")
    parts = _medusa_monster_parts(dif, alias)
    stmts = [W._ver_guard(parts, b.get("version"), "Medusa monster " + alias),
             W._update("medusa_monster_rules", {"difficulty": dif, "template_alias": alias}, vals)]
    return W._write(ctx, [common.scope(parts[0][0], parts[0][1])], "Medusa %s %s: %s" % (
        W.DIFFICULTY[dif], alias, ", ".join("%s %s" % (k, v) for k, v in vals.items())), stmts,
        ["medusa_monster_rules.%s" % c for c in vals], guard=["medusa"], target="medusa " + alias)


@W.M.post("medusa/loot")
def medusa_loot(ctx):
    """POST {difficulty, template_alias, version, rules: [{loot_index?, item_id, chance_basis_points, minimum_quantity,
    maximum_quantity, enabled}]} - the whole drop list of one Medusa monster."""
    b = ctx.body
    dif, alias = _alias(ctx, b)
    rules = list(b.get("rules") or [])
    if len(rules) > W.LOOT_RULES_MAX:
        raise Bad("at most %d drops" % W.LOOT_RULES_MAX)
    used = {int(r["loot_index"]) for r in rules if r.get("loot_index") not in (None, "")}
    free = [i for i in range(W.LOOT_RULES_MAX) if i not in used]
    rows, seen = [], set()
    for i, r in enumerate(rules):
        what = "drop %d" % (i + 1)
        li = W._int(r.get("loot_index"), 0, W.LOOT_RULES_MAX - 1, what + " index", null=True)
        if li is None:
            li = free.pop(0)
        if li in seen:
            raise Bad("two drops use index %d" % li)
        seen.add(li)
        pid, meta = W._item(ctx, r.get("item_id"), what + " item")
        mn = W._int(r.get("minimum_quantity", 1), 1, 255, what + " minimum quantity")
        rows.append({"difficulty": dif, "template_alias": alias, "loot_index": li, "item_id": pid,
                     "chance_basis_points": W._int(r.get("chance_basis_points"), 1, 10000, what + " chance"),
                     "minimum_quantity": mn, "maximum_quantity": W._int(r.get("maximum_quantity", mn), mn, 255, what + " maximum quantity"),
                     "enabled": W._bool(r.get("enabled", True))})
    parts = _medusa_loot_parts(dif, alias)
    keep = sorted(r["loot_index"] for r in rows)
    stmts = [W._ver_guard(parts, b.get("version"), "Medusa loot of " + alias),
             "DELETE FROM medusa_monster_loot_rules WHERE difficulty = %d AND template_alias = %s%s" % (
                 dif, lit(alias), (" AND loot_index NOT IN (%s)" % ", ".join(str(x) for x in keep)) if keep else "")]
    stmts += [W._upsert("medusa_monster_loot_rules", ["difficulty", "template_alias", "loot_index"], r) for r in rows]
    return W._write(ctx, [common.scope(parts[0][0], parts[0][1])], "Medusa %s %s loot: %d drops" % (W.DIFFICULTY[dif], alias, len(rows)),
                  stmts, ["medusa_monster_loot_rules.*"], guard=["medusa"], target="medusa loot " + alias)


@W.M.post("medusa/rewards")
def medusa_rewards(ctx):
    """POST {difficulty, version, rules: [{reward_kind 1|2, threshold, honor_points, title|null}]} - the honour table of one
    difficulty (kind 1: not finished, by score 0..2999; kind 2: finished, by seconds 1..2400, the last one 2400)."""
    b = ctx.body
    dif = W._int(b.get("difficulty"), 1, 3, "difficulty")
    titles = {int(t) for t in W._q(ctx, "(SELECT coalesce(json_agg(title), '[]') FROM medusa_reward_title_definitions)")}
    rows, seen = [], set()
    for i, r in enumerate(b.get("rules") or []):
        k = W._int(r.get("reward_kind"), 1, 2, "row %d kind" % (i + 1))
        th = W._int(r.get("threshold"), 0 if k == 1 else 1, 2999 if k == 1 else 2400,
                  "row %d %s" % (i + 1, "score" if k == 1 else "seconds"))
        if (k, th) in seen:
            raise Bad("two rows use the same %s %d" % ("score" if k == 1 else "time", th))
        seen.add((k, th))
        title = W._int(r.get("title"), 1, 6, "row %d title" % (i + 1), null=True)
        if title is not None and (k != 2 or title not in titles):
            raise Bad("row %d: a title can only be given for a finished run, and must be one of the 6 Medusa titles" % (i + 1))
        rows.append({"difficulty": dif, "reward_kind": k, "threshold": th,
                     "honor_points": W._int(r.get("honor_points"), 1, W.INT_MAX, "row %d honour" % (i + 1)), "title": title})
    if len(rows) > 64:
        raise Bad("at most 64 rows")
    parts = _medusa_reward_parts(int(dif))
    stmts = [W._ver_guard(parts, b.get("version"), "the Medusa honour table"),
             "DELETE FROM medusa_completion_reward_rules WHERE difficulty = %d" % dif]
    stmts += [common.insert_sql("medusa_completion_reward_rules", r) for r in rows]
    return W._write(ctx, [common.scope(parts[0][0], parts[0][1])], "Medusa %s honour table: %d rows" % (W.DIFFICULTY[dif], len(rows)),
                  stmts, ["medusa_completion_reward_rules.*"], guard=["medusa"], target="medusa rewards")


@W.M.post("medusa/title")
def medusa_title(ctx):
    """POST {title, version, display_name, physical_attack_basis_points, magic_attack_basis_points, physical_defense_basis_points,
    magic_defense_basis_points} - name and stat bonus of one Medusa title (the client title id stays: players own it)."""
    b = ctx.body
    t = W._int(b.get("title"), 1, 6, "title")
    vals = {"display_name": W._text(b.get("display_name"), "title name", 80)}
    for c in ("physical_attack_basis_points", "magic_attack_basis_points", "physical_defense_basis_points",
              "magic_defense_basis_points"):
        vals[c] = W._int(b.get(c), 1, 10000, c.replace("_basis_points", "").replace("_", " ") + " bonus (0.01 % - 100 %)")
    parts = _title_parts(int(t))
    stmts = [W._ver_guard(parts, b.get("version"), "the Medusa title"),
             W._update("medusa_reward_title_definitions", {"title": t}, vals)]
    return W._write(ctx, [common.scope(parts[0][0], parts[0][1])], "Medusa title %d: %s" % (t, vals["display_name"]), stmts,
                  ["medusa_reward_title_definitions.%s" % c for c in vals], guard=["medusa"], target="medusa title")
