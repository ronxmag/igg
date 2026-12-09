"""modules/_monster_curve_math.py - the game server's monster-curve maths, exactly (MONSTER-CURVES, W27).

Mirrors server Application/World/MonsterCurves.cs and Game/MonsterCombatProfileCatalog.cs:
  * a curve is [[level, percent], ...] (1-16 points, level 1-200, percent 10-500), linear between points, flat outside;
    between two points the value is rounded to 4 decimals HALF-EVEN (C# decimal.Round(x, 4));
  * Scale(v, pct): v unchanged at 100 or when v <= 0, else round(v * pct / 100) AWAY FROM ZERO, at least 1, clamped;
  * a group curve (normal / elite / boss / islandN) replaces the map's "all" curve for that group; no curve = 100;
  * the profile formula (Reborn V1) from the level and the published rank.
Decimal arithmetic throughout (28 digits, like C# decimal), never floats. Used by modules/curves.py and its parity test.
"""
from decimal import Decimal, ROUND_HALF_EVEN, ROUND_HALF_UP

D100 = Decimal(100)
Q4 = Decimal("0.0001")
UINT_MAX = 4_294_967_295
INT_MAX = 2_147_483_647
MIN_PCT, MAX_PCT, MAX_POINTS = Decimal(10), Decimal(500), 16
STATS = ("hp", "attack", "defence", "ratings")
RANKS = ("normal", "elite", "boss")
ISLANDS = tuple("island%d" % i for i in range(1, 9))
GROUPS = ("all",) + RANKS + ISLANDS
CODE_BUILT = {200, 204, 205, 207}
# MonsterAggroPolicy.PassiveTemplates + LelantineFarmDogPolicy (attack stays 1, never curved)
PASSIVE = {"A_normals_greecewarrior_001", "A_normalsA_greecewarrior_001", "A_normals_greecewarrior_003",
           "A_normals_greecewarrior_008"} | {"A_normal%s_%s_001" % (k, s) for k in "ABCD" for s in ("male", "famale")}


class CurveError(ValueError):
    pass


def clean_points(points):
    """Validated, sorted [[level, Decimal percent]]; raises CurveError with plain words (the table CHECK's rules)."""
    if not isinstance(points, list) or not 1 <= len(points) <= MAX_POINTS:
        raise CurveError("a curve needs 1 to %d points" % MAX_POINTS)
    out = []
    for p in points:
        try:
            lv, pct = int(p[0]), Decimal(str(p[1]))
        except (TypeError, ValueError, IndexError, ArithmeticError):
            raise CurveError("every point is [level, percent]")
        if not 1 <= lv <= 200:
            raise CurveError("levels go from 1 to 200 (got %s)" % p[0])
        if not MIN_PCT <= pct <= MAX_PCT:
            raise CurveError("percent goes from 10 to 500 (got %s)" % p[1])
        out.append([lv, pct.quantize(Decimal("0.01"), ROUND_HALF_EVEN)])
    out.sort(key=lambda x: x[0])
    for a, b in zip(out, out[1:]):
        if a[0] == b[0]:
            raise CurveError("level %d appears twice" % a[0])
    return out


def at(points, level):
    """MonsterCurve.At."""
    if not points:
        return D100
    p = sorted(([int(a), Decimal(str(b))] for a, b in points), key=lambda x: x[0])
    level = int(level)
    if level <= p[0][0]:
        return p[0][1]
    if level >= p[-1][0]:
        return p[-1][1]
    for i in range(1, len(p)):
        if level > p[i][0]:
            continue
        (l0, v0), (l1, v1) = p[i - 1], p[i]
        return v1 if l1 == l0 else (v0 + (v1 - v0) * (level - l0) / Decimal(l1 - l0)).quantize(Q4, ROUND_HALF_EVEN)
    return p[-1][1]


def percent(curves, group, stat, level):
    """MonsterCurveSet.Percent: curves = {(group, stat): points}."""
    if not curves:
        return D100
    if group and group != "all" and (group, stat) in curves:
        return at(curves[(group, stat)], level)
    if ("all", stat) in curves:
        return at(curves[("all", stat)], level)
    return D100


def scale(value, pct, maximum=INT_MAX):
    """MonsterCurves.Scale (uint and int forms)."""
    value = int(value)
    pct = Decimal(pct)
    if pct == D100 or value <= 0:
        return value
    v = (Decimal(value) * pct / D100).quantize(Decimal(1), ROUND_HALF_UP)
    return int(max(Decimal(1), min(Decimal(maximum), v)))


def rank_group(elite, boss):
    return "boss" if boss else "elite" if elite else "normal"


def formula(level, elite=False, boss=False):
    """MonsterCombatProfileCatalog.Resolve (integer maths, rank scale in basis points)."""
    L = max(1, min(10000, int(level)))
    bp = 13000 if boss else 11500 if elite else 10000
    s = lambda v: max(0, min(INT_MAX, (v * bp) // 10000))
    return {"physical_attack": s(21 + 3 * L + L // 3), "magic_attack": s(23 + 3 * L + L // 2),
            "physical_defense": s(10 + 6 * L + (L * L) // 10), "magic_defense": s(10 + 5 * L + (L * L) // 12),
            "hit": s(100 + 20 * L), "dodge": s(50 + 12 * L), "critical": s(25 + 8 * L), "critical_resistance": s(25 + 10 * L)}


PROFILE_STAT = {"physical_attack": "attack", "magic_attack": "attack", "physical_defense": "defence", "magic_defense": "defence",
                "hit": "ratings", "dodge": "ratings", "critical": "ratings", "critical_resistance": "ratings"}


def curved_profile(map_id, template, profile, explicit, curves, elite, boss, pet, suggested=False):
    """MonsterCombatProfileCatalog.ApplyCurve: profile = the resolved values (formula, passive clamp, explicit GM values,
    suggested attack already in); explicit = the set of fields an operator value fixed; returns the curved profile."""
    if not curves or int(map_id) in CODE_BUILT or pet:
        return dict(profile)
    group = rank_group(elite, boss)
    level = max(1, min(10000, int(profile.get("level") or 1)))
    passive = template in PASSIVE
    pct = {"attack": D100 if passive else percent(curves, group, "attack", level),
           "defence": percent(curves, group, "defence", level), "ratings": percent(curves, group, "ratings", level)}
    out = dict(profile)
    for c, g in PROFILE_STAT.items():
        if c in explicit or (c == "physical_attack" and suggested):
            continue
        out[c] = scale(profile[c], pct[g])
    return out


def spawn_health(map_id, packet_hp, level, elite, boss, pet, hp_explicit, curves):
    """MonsterCurves.SpawnHealth (level = the packet tier, which a spawn edit's level rewrites)."""
    if packet_hp <= 0 or int(map_id) in CODE_BUILT or pet or hp_explicit or not curves:
        return int(packet_hp)
    return scale(packet_hp, percent(curves, rank_group(elite, boss), "hp", max(1, min(10000, int(level)))), UINT_MAX)


def atlantis_hp(base, level, party, stage):
    """AtlantisSpawnBalancePolicy.Resolve: base x level^2 x stage% x party% / (90^2 x 100 x 100), integer maths."""
    return min(base * level * level * (100 + 5 * (stage - 1)) * (100 + 50 * (party - 1)) // (90 * 90 * 100 * 100), UINT_MAX)


def to_json_points(points):
    return [[int(a), float(b)] for a, b in points]
